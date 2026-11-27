using System.Runtime.InteropServices;
using System.Text;

namespace Coax.Desktop.Services;

/// <summary>
/// 复制为 HTML（R2）：生成 Windows CF_HTML 片段并同时写纯文本。
/// <para>
/// CF_HTML 要求头里带 StartHTML / EndHTML / StartFragment / EndFragment 的字节偏移
/// （UTF-8，未编码文本按 1 字节估算后实际写入）。偏移按最终字节串计算一次。
/// </para>
/// </summary>
public static class HtmlClipboard
{
    private const string HeaderTemplate =
        "Version:1.0\r\n" +
        "StartHTML:{0:D10}\r\n" +
        "EndHTML:{1:D10}\r\n" +
        "StartFragment:{2:D10}\r\n" +
        "EndFragment:{3:D10}\r\n" +
        "SourceURL:about:blank\r\n";

    private const string Prefix =
        "<html><body><!--StartFragment-->";

    private const string Suffix =
        "<!--EndFragment--></body></html>";

    /// <summary>拼出完整的 CF_HTML 负载（偏移正确可直接放进剪贴板）。</summary>
    public static string BuildCfHtml(string fragmentHtml)
    {
        var prefix = Prefix;
        var suffix = Suffix;
        // 头部长度会随偏移位数变化：先估一个足够长的头，再按真实长度回填。
        var header = string.Format(HeaderTemplate, 0, 0, 0, 0);
        var startHtml = header.Length;
        var startFragment = startHtml + prefix.Length;
        var endFragment = startFragment + fragmentHtml.Length;
        var endHtml = endFragment + suffix.Length;
        header = string.Format(HeaderTemplate, startHtml, endHtml, startFragment, endFragment);
        return header + prefix + fragmentHtml + suffix;
    }

    /// <summary>在片段里转义 HTML 文本。</summary>
    public static string Escape(string text) =>
        text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    private const uint GmemMoveable = 0x0002;
    private const uint CfUnicodeText = 13;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    /// <summary>
    /// 同时写 CF_UNICODETEXT 与 "HTML Format"。返回是否成功（剪贴板被占用时重试 3 次）。
    /// </summary>
    public static bool TrySet(string fragmentHtml, string plainText)
    {
        var html = BuildCfHtml(fragmentHtml);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                Thread.Sleep(20);
                continue;
            }
            try
            {
                if (!EmptyClipboard()) return false;
                var htmlFormat = RegisterClipboardFormatW("HTML Format");
                if (htmlFormat == 0) return false;
                if (!SetText(CfUnicodeText, plainText)) return false;
                if (!SetText(htmlFormat, html)) return false;
                return true;
            }
            finally
            {
                CloseClipboard();
            }
        }
        return false;
    }

    private static bool SetText(uint format, string text)
    {
        var bytes = Encoding.Unicode.GetBytes(text + "\0");
        var mem = GlobalAlloc(GmemMoveable, (UIntPtr)bytes.Length);
        if (mem == IntPtr.Zero) return false;
        var owned = true;
        try
        {
            Marshal.Copy(bytes, 0, mem, bytes.Length);
            if (SetClipboardData(format, mem) == IntPtr.Zero) return false;
            // 所有权交给系统：成功时不能再 GlobalFree。
            owned = false;
            return true;
        }
        finally
        {
            if (owned) GlobalFree(mem);
        }
    }
}
