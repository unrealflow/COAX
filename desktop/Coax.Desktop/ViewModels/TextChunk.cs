namespace Coax.Desktop.ViewModels;

/// <summary>
/// 大段只读文本的虚拟化分块（工具输出全文 / 回合快照 diff）。
/// 视图侧挂在 <c>VirtualizingStackPanel</c> 上，滚动时只为可见块付一次 <c>TextLayout</c>；
/// 完整正文仍留在视图模型的字符串属性上（「Copy」与探针读数不受影响）。
/// </summary>
public sealed class TextChunk
{
    /// <summary>单块字符预算：16K 字符约 200 行等宽文本，单块排版成本远低于整段。</summary>
    public const int ChunkChars = 16_384;

    private TextChunk(string text) => Text = text;

    public string Text { get; }

    /// <summary>切块：块尾尽量落在换行之后；单行超过预算（压缩过的 JSON）时按字符数硬切。</summary>
    public static List<TextChunk> Split(string text)
    {
        var chunks = new List<TextChunk>(Math.Max(1, text.Length / ChunkChars + 1));
        var pos = 0;
        while (pos < text.Length)
        {
            var end = Math.Min(text.Length, pos + ChunkChars);
            if (end < text.Length)
            {
                var newline = text.LastIndexOf('\n', end - 1, end - pos);
                if (newline >= pos) end = newline + 1;
            }
            chunks.Add(new TextChunk(text[pos..end]));
            pos = end;
        }
        return chunks;
    }
}
