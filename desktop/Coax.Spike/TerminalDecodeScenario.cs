using System.Text;
using Coax.Desktop.Services;

namespace Coax.Spike;

/// <summary>
/// <c>terminal-decode</c>：终端输出解码的回归矩阵。钉住两条历史故障：
/// 1) GB18030 取自 System.Text.Encoding.CodePages，未注册 provider 时静态初始化抛异常，
///    整个类型不可用、泵线程随之停摆（终端出现第一个非 ASCII 字符后永久无输出，grok 的 TUI 就是这样全黑）；
/// 2) TUI 帧整段没有换行，若判定要等 4 KiB，小帧（--minimal / 增量重绘）会一直不出字；
/// 3) 读块正好停在完整汉字末尾时，判定若把该字的首字节留在样本里，合法 UTF-8 会被判成非法并落到
///    GB18030，此后整场输出乱码（git 中文提交信息偶现乱码的根因）。
/// </summary>
internal static class TerminalDecodeScenario
{
    public static void Run(List<string> failures)
    {
        Console.WriteLine("=== 场景 terminal-decode：UTF-8 / GB18030 解码与帧完整性 ===");
        void Check(string name, bool ok, string detail = "")
        {
            Console.WriteLine($"  [{(ok ? "ok" : "FAIL")}] {name}{(ok ? "" : "  " + detail)}");
            if (!ok) failures.Add("terminal-decode: " + name + (detail.Length > 0 ? "  " + detail : ""));
        }

        // —— 1) 无换行的非 ASCII 立刻出字 ——
        var d1 = new TerminalTextDecoder();
        var t1 = d1.Push(Encoding.UTF8.GetBytes("≡ main"));
        Check("无换行 UTF-8 立即出字", t1.Contains('≡') && t1.Contains("main"), $"out='{t1}'");

        // —— 2) TUI 帧整段还原（6 KB 以上、无换行、框线 + 真彩色），按管道读块喂入 ——
        var sb = new StringBuilder();
        sb.Append("\u001b[?1049h\u001b[?2026h");
        for (var row = 1; row <= 30; row++)
            sb.Append($"\u001b[{row};1H\u001b[38;2;225;225;225;48;2;20;20;20m╭──── ≡ main ────╮");
        sb.Append("\u001b[?2026l");
        var frame = sb.ToString();
        var frameBytes = Encoding.UTF8.GetBytes(frame);
        var d2 = new TerminalTextDecoder();
        var out2 = new StringBuilder();
        for (var i = 0; i < frameBytes.Length; i += 1024)
            out2.Append(d2.Push(frameBytes.AsSpan(i, Math.Min(1024, frameBytes.Length - i))));
        Check("TUI 帧整段还原", out2.ToString() == frame,
            $"out={out2.Length}/{frame.Length} bytes={frameBytes.Length}");

        // —— 3) GBK（cmd 在 chcp 936 下的中文）按 GB18030 解出 ——
        var d3 = new TerminalTextDecoder();
        var gbkOut = "";
        var gbkErr = "";
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var gbk = Encoding.GetEncoding(936);
            gbkOut = d3.Push(gbk.GetBytes("你好世界\r\n"));
        }
        catch (Exception ex)
        {
            gbkErr = ex.GetType().Name + ": " + ex.Message;
        }
        Check("GBK 中文按 GB18030 解出", gbkErr.Length == 0 && gbkOut.Contains("你好世界"),
            $"out='{gbkOut}' err={gbkErr}");

        // —— 4) 跨块拆开的 UTF-8 字符不能吞 ——
        var d4 = new TerminalTextDecoder();
        var box = Encoding.UTF8.GetBytes(new string('x', 32) + "╭");
        var p1 = d4.Push(box.AsSpan(0, box.Length - 1));
        var p2 = d4.Push(box.AsSpan(box.Length - 1));
        var joined = p1 + p2;
        Check("跨块 UTF-8 续接", joined.Contains('╭') && !joined.Contains('\uFFFD'), $"out='{joined}'");

        // —— 4b) 读块以完整汉字结尾、且样本里已有换行：必须仍判 UTF-8 ——
        // 判定只剔除续接字节、把首字节留在样本里时，合法前缀会被判成非法，落到 GB18030 后整段乱码。
        var d4b = new TerminalTextDecoder();
        var chinese = "docs: 补充并行工作区合并\r\n后回到同一基线";
        var tailOut = d4b.Push(Encoding.UTF8.GetBytes(chinese));
        Check("以完整汉字结尾判 UTF-8", tailOut == chinese, $"out='{tailOut}'");

        // —— 4c) 管道切块正好停在汉字边界、换行在下一块（真实偶现的读块形态） ——
        var d4c = new TerminalTextDecoder();
        var line = "backup-pre-rebase e6c6691 docs: 补充并行工作区合并后回到同一基线的步骤\r\n";
        var lineBytes = Encoding.UTF8.GetBytes(line);
        var head = Encoding.UTF8.GetByteCount("backup-pre-rebase e6c6691 docs: 补充并行工作区合并后回到同一基线的步骤");
        var partA = d4c.Push(lineBytes.AsSpan(0, head));
        var partB = d4c.Push(lineBytes.AsSpan(head));
        var joinedLine = partA + partB;
        Check("汉字边界切块续接判 UTF-8", joinedLine == line, $"out='{joinedLine}'");

        // —— 5) 任意字节不抛异常（一次异常就能带走整条泵线程） ——
        var d5 = new TerminalTextDecoder();
        var rnd = new Random(12345);
        var buf = new byte[64];
        var threw = "";
        try
        {
            for (var n = 0; n < 2000; n++)
            {
                rnd.NextBytes(buf);
                _ = d5.Push(buf.AsSpan(0, rnd.Next(1, buf.Length)));
            }
        }
        catch (Exception ex)
        {
            threw = ex.GetType().Name + ": " + ex.Message;
        }
        Check("随机字节不抛异常", threw.Length == 0, threw);

        // —— 6) 走完上面的流程后 GB18030 可取到（provider 由解码器负责注册） ——
        var cpErr = "";
        try { _ = Encoding.GetEncoding(54936); }
        catch (Exception ex) { cpErr = ex.GetType().Name; }
        Check("GB18030 可取到", cpErr.Length == 0, cpErr);
    }
}
