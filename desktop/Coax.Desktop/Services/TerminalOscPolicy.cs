using System.Text;
using ChatACP.WorkerServer.Core.Workers;
using Coax.Acp;

namespace Coax.Desktop.Services;

/// <summary>
/// 终端 OSC 52（剪贴板）与 OSC 8（超链接）统一策略（B1-3 / S-10）：默认禁止终端写系统剪贴板，
/// 限制单次写入大小与链接表规模，只允许 http/https 链接；文件引用须落在工作区内。
/// </summary>
public static class TerminalOscPolicy
{
    /// <summary>默认禁止 OSC 52 写系统剪贴板（旧路径与 XTerm 控件路径同口径）。</summary>
    public static bool ClipboardWriteEnabled => false;

    /// <summary>单次 OSC 52 写入上限（解码后字节）。</summary>
    public const int MaxClipboardWriteBytes = 100 * 1024;

    /// <summary>OSC 8 链接 URI 最大长度。</summary>
    public const int MaxLinkUriLength = 2048;

    /// <summary>终端链接表 / 去重表容量上限。</summary>
    public const int MaxLinks = 512;

    /// <summary>OSC 52 选择子：只接受 c / s / p（可组合）。</summary>
    public static bool IsAllowedClipboardSelection(string? selection)
    {
        if (string.IsNullOrEmpty(selection) || selection.Length > 3) return false;
        foreach (var ch in selection)
            if (ch is not ('c' or 's' or 'p')) return false;
        return true;
    }

    /// <summary>
    /// 校验并解码 OSC 52 写入：开关关闭、非法选择子、读取请求（空 base64）、解码后超限或畸形
    /// 一律返回 false；仅策略允许时输出文本。
    /// </summary>
    public static bool TryDecodeClipboardWrite(string selection, string? base64, out string text)
    {
        text = "";
        if (!ClipboardWriteEnabled) return false;
        if (!IsAllowedClipboardSelection(selection)) return false;
        if (string.IsNullOrEmpty(base64)) return false; // 读取请求不回应
        // 解码前按 base64 长度估算：decoded ≈ len/4*3（向上取整），超限直接丢弃。
        if ((long)base64.Length * 3 / 4 > MaxClipboardWriteBytes) return false;
        try
        {
            var bytes = Convert.FromBase64String(base64);
            if (bytes.Length > MaxClipboardWriteBytes) return false;
            text = Encoding.UTF8.GetString(bytes);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>http / https 绝对地址。</summary>
    public static bool IsHttpLink(string? link)
    {
        if (string.IsNullOrWhiteSpace(link)) return false;
        if (!Uri.TryCreate(link.Trim(), UriKind.Absolute, out var uri)) return false;
        return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
    }

    /// <summary>OSC 8 允许的 URI：长度有上限且只允许 http / https。</summary>
    public static bool IsAllowedLinkUri(string? uri) =>
        !string.IsNullOrWhiteSpace(uri) && uri!.Length <= MaxLinkUriLength && IsHttpLink(uri);

    /// <summary>
    /// 终端行内 <c>path[:line[:col]]</c> 文件引用：剥掉行列后缀后按工作区策略解析，
    /// 必须在工作区内（含符号链接真实路径校验）才放行。
    /// </summary>
    public static bool TryResolveFileReference(string? reference, string? workspaceRoot, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(reference) || string.IsNullOrWhiteSpace(workspaceRoot)) return false;
        var raw = FileRefParser.TryParse(reference.Trim(), out var parsed) ? parsed.Path : reference.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (IsHttpLink(raw)) return false;
        return WorkspacePolicy.TryResolveInWorkspace(workspaceRoot, raw, allowAbsolute: true,
            requireExists: false, out fullPath, out _);
    }
}
