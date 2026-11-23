using System.Text.RegularExpressions;

namespace ChatACP.WorkerServer.Core.Text;

/// <summary>
/// ANSI / VT 控制序列的显示清洗（查看器、日志、聊天正文共用）。
///
/// 终端回放、测试日志与工具输出常带 <c>ESC[...m</c> 之类的序列；直接塞进 TextBlock
/// 会留下一串 <c>[1m[30m</c> 与不可见控制字符，读起来就是乱码。解码（UTF-8/GB18030）
/// 与终端仿真各自有实现，这里只负责「按纯文本显示」时的剥离。
/// </summary>
public static class AnsiText
{
    /// <summary>OSC：ESC ] … BEL 或 ESC \（终端标题 / 超链接）。</summary>
    private static readonly Regex Osc = new(
        "\u001b\\].*?(?:\u0007|\u001b\\\\)", RegexOptions.Compiled | RegexOptions.Singleline);

    /// <summary>CSI：参数可含 '?'，带中间字节，最终字节 0x40–0x7E。</summary>
    private static readonly Regex Csi = new(
        "\u001b\\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled);

    /// <summary>字符集选择：<c>ESC ( B</c> / <c>ESC ) 0</c> 这类三字节序列（终端回放里常见）。</summary>
    private static readonly Regex EscCharset = new(
        "\u001b[()*+\\-./][0-9A-Za-z]", RegexOptions.Compiled);

    /// <summary>
    /// 两字节 ESC 序列（字符集选择、保存/恢复光标等）。
    /// 必须跳过 <c>ESC [</c> / <c>ESC ]</c> 这两个引入符：<see cref="StripNonSgr"/> 保留的 SGR
    /// 仍以 <c>ESC [</c> 开头，被这里吃掉一个字符就会剩下一串 <c>31m</c> 直接显示成乱码。
    /// </summary>
    private static readonly Regex Esc2 = new("\u001b(?![\\[\\]])[@-_]", RegexOptions.Compiled);

    /// <summary>孤立 ESC：后面不再跟一段保留的 SGR（<c>ESC[…m</c>）。</summary>
    private static readonly Regex LoneEsc = new("\u001b(?!\\[[0-9;?]*[ -/]*m)", RegexOptions.Compiled);

    /// <summary>去掉整段 ANSI（SGR 颜色也一并去掉），返回可直接显示的纯文本。</summary>
    public static string Strip(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('\u001b') < 0) return text ?? "";
        var s = Osc.Replace(text, "");
        s = EscCharset.Replace(s, "");
        s = Csi.Replace(s, "");
        s = Esc2.Replace(s, "");
        return s.Replace("\u001b", "", StringComparison.Ordinal);
    }

    /// <summary>
    /// 只去掉「无法按颜色表达」的控制序列，保留 SGR（ESC[…m）供 CodeText 着色。
    /// 用于工具详情这类既想要颜色、又不能把清行/光标序列当正文的地方。
    /// </summary>
    public static string StripNonSgr(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('\u001b') < 0) return text ?? "";
        var s = Osc.Replace(text, "");
        s = EscCharset.Replace(s, "");
        s = Csi.Replace(s, match => match.Value.EndsWith('m') ? match.Value : "");
        s = Esc2.Replace(s, "");
        // 保留的 SGR 以 ESC[ 开头，不能按字节清 ESC（否则正文会剩下 "31m" 这类残串）；
        // 只清掉不再引入任何序列的孤立 ESC。
        return LoneEsc.Replace(s, "");
    }
}
