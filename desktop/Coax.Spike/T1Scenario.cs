using System.Text;
using Coax.Desktop.Services;

namespace Coax.Spike;

/// <summary>
/// t1 场景：终端专项 T1 验收（review round-02 的 P0 缺口 R4）。
/// ① TerminalHost 经 ConPTY 真启 pwsh：收到 VT 输出、回显命令、进程可停。
/// ② VtScreen 网格解析确定性断言：CUP / ED / EL / SGR 16+256+truecolor+反显 / 底行滚动 /
///    alternate screen 进出还原 / DECSTBM 滚动区。
/// </summary>
public static class T1Scenario
{
    public static async Task RunAsync(string cwd, List<string> failures)
    {
        await HostSmokeAsync(cwd, failures);
        VtAssertions(failures);
    }

    // ---------- ① ConPTY 真进程冒烟 ----------

    private static async Task HostSmokeAsync(string cwd, List<string> failures)
    {
        Console.WriteLine("== TerminalHost (ConPTY) smoke ==");
        using var host = new TerminalHost();
        var got = new StringBuilder();
        var done = new TaskCompletionSource();
        host.DataReceived += s =>
        {
            lock (got)
            {
                got.Append(s);
                if (got.ToString().Contains("COAX-T1-MARK")) done.TrySetResult();
            }
        };
        try
        {
            // shellOverride=cmd.exe：分离「ConPTY 通道问题」与「pwsh/PSReadLine 特有行为」
            host.Start(cwd, shellOverride: Environment.GetEnvironmentVariable("COAX_T1_SHELL"));
        }
        catch (Exception ex)
        {
            failures.Add("TerminalHost.Start 抛异常: " + ex.Message);
            return;
        }

        // 诊断：子进程是否被附着到了我们（父）的控制台？预期走 ConPTY（不在本控制台列表里）。
        var mine = ConsoleProcs();
        var childIn = host.ChildPid != 0 && mine.Contains(host.ChildPid);
        var names = mine.Select(pid =>
        {
            try { return pid + "=" + System.Diagnostics.Process.GetProcessById(pid).ProcessName; }
            catch { return pid + "=gone"; }
        });
        Console.WriteLine($"  consoleProcs(parent) = [{string.Join(',', names)}]");
        Console.WriteLine($"  childPid={host.ChildPid} selfPid={Environment.ProcessId} childOnParentConsole={childIn}（true=异常）");

        // 诊断：标题与回显通道。若 child 在父控制台，它启动会改父控制台标题；若在 conpty，标题序列走管道。
        var titleBefore = ConsoleTitle();
        Console.WriteLine($"  consoleTitle before-start = '{titleBefore}'");

        // 等 pwsh 横幅/提示符（首字节最长 15s）
        var sawAny = WaitContains(got, _ => true, TimeSpan.FromSeconds(15));
        Console.WriteLine($"  started     : {host.ShellName}, IsRunning={host.IsRunning}, firstBytes={sawAny}");
        Console.WriteLine($"  consoleTitle after-start = '{ConsoleTitle()}'");
        if (!sawAny || !host.IsRunning)
        {
            failures.Add("ConPTY 启动后 15s 内无输出或未存活");
            host.Stop();
            return;
        }

        // 命令回显与输出
        await host.SendAsync("Write-Host COAX-T1-MARK\r");
        Console.WriteLine($"  inputWrite   : LastWriteError={host.LastWriteError ?? "null(成功)"}");
        var sawMark = done.Task.Wait(TimeSpan.FromSeconds(20));
        Console.WriteLine($"  echo/output : COAX-T1-MARK seen={sawMark}");
        if (!sawMark)
        {
            failures.Add("ConPTY 下命令输出 20s 内未回显 COAX-T1-MARK");
            string tail;
            int lenBefore, lenAfter;
            lock (got) { tail = got.ToString()[^Math.Min(500, got.ToString().Length)..]; lenBefore = got.Length; }
            Console.WriteLine("  got-len     : " + lenBefore);
            Console.WriteLine("  got-tail    : " + tail.Replace("\x1b", "<E>").Replace("\r", "<CR>").Replace("\n", "<LF>\n"));
            host.Resize(110, 25); // 触发 conhost 回绘：判断输出泵是否还活着
            await Task.Delay(2000);
            lock (got) lenAfter = got.Length;
            Console.WriteLine($"  afterResize : got {lenBefore} -> {lenAfter}（差值>0 = 泵活着，收到回绘）");
        }

        host.Stop();
        await Task.Delay(500);
        Console.WriteLine($"  afterStop   : IsRunning={host.IsRunning}");
    }

    /// <summary>轮询累积缓冲，直到谓词命中或超时。</summary>
    private static bool WaitContains(StringBuilder got, Func<string, bool> pred, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            lock (got) if (pred(got.ToString())) return true;
            Thread.Sleep(100);
        }
        lock (got) return pred(got.ToString());
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern int GetConsoleProcessList(int[] lpProcessList, int dwProcessCount);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetConsoleTitle(System.Text.StringBuilder lpConsoleTitle, int nSize);

    /// <summary>当前（父）控制台标题。</summary>
    private static string ConsoleTitle()
    {
        var sb = new StringBuilder(512);
        var n = GetConsoleTitle(sb, 512);
        return n > 0 ? sb.ToString(0, n) : "";
    }

    /// <summary>当前控制台所附着的全部进程 pid。</summary>
    private static HashSet<int> ConsoleProcs()
    {
        var buf = new int[256];
        var n = GetConsoleProcessList(buf, buf.Length);
        var set = new HashSet<int>();
        for (var i = 0; i < n; i++) set.Add(buf[i]);
        return set;
    }

    // ---------- ② VtScreen 确定性断言 ----------

    private static void VtAssertions(List<string> failures)
    {
        Console.WriteLine("== VtScreen assertions ==");
        void Check(string name, bool ok, string detail = "")
        {
            Console.WriteLine($"  [{(ok ? "ok" : "FAIL")}] {name}{(ok ? "" : "  " + detail)}");
            if (!ok) failures.Add("VtScreen: " + name + (detail.Length > 0 ? "  " + detail : ""));
        }

        static string RowText(VtScreen s, int y)
        {
            var row = s.Render()[y];
            return string.Concat(row.Select(seg => seg.Text)).TrimEnd();
        }

        // CUP + 文字
        var s = new VtScreen(10, 4);
        s.Feed("\x1b[2;3HAB");
        Check("CUP 放字", RowText(s, 1).Trim() == "AB", $"row1='{RowText(s, 1)}'");

        // ED 2 清屏
        s.Feed("\x1b[2J");
        Check("ED2 清屏", RowText(s, 1) == "", $"row1='{RowText(s, 1)}'");

        // EL 0 行内擦除
        var s2 = new VtScreen(10, 4);
        s2.Feed("0123456789\r\nabcdefghij");
        s2.Feed("\x1b[2;5H\x1b[K");
        Check("EL0 行擦除", RowText(s2, 1) == "abcd", $"row1='{RowText(s2, 1)}'");

        // SGR：16 色 / 256 色 / truecolor / 反显（反显用显式双色，交换后 Fg=原Bg）
        var s3 = new VtScreen(20, 2);
        s3.Feed("\x1b[31mR\x1b[0m\x1b[38;5;196mQ\x1b[0m\x1b[38;2;12;34;56mT\x1b[0m\x1b[32;41m\x1b[7mV\x1b[0m");
        var row = s3.Render()[0];
        Check("SGR 16 色", row[0].Fg == 1, $"fg={row[0].Fg}");
        Check("SGR 256 色", row[1].Fg == 196, $"fg={row[1].Fg}");
        Check("SGR truecolor", (row[2].Fg & 0x01000000) != 0 && (row[2].Fg & 0xFF) == 56, $"fg=0x{row[2].Fg:X8}");
        Check("SGR 反显", row[3].Fg == 1 && row[3].Bg == 2, $"fg={row[3].Fg} bg={row[3].Bg}");

        // 宽字符 / 代理对 / 组合字符（wcwidth + 组合字符挂左邻主格）
        var w1 = new VtScreen(6, 1);
        w1.Feed("你A");
        Check("宽字符占两格", w1.CursorX == 3, $"cursorX={w1.CursorX}");
        var w1b = new VtScreen(6, 1);
        w1b.Feed("A\u0301");
        Check("组合字符挂主格", w1b.CursorX == 1 &&
            string.Concat(w1b.Render()[0].Select(x => x.Text)).StartsWith("A\u0301", StringComparison.Ordinal),
            $"cursorX={w1b.CursorX} text='{string.Concat(w1b.Render()[0].Select(x => x.Text))}'");

        var w2 = new VtScreen(6, 1);
        w2.Feed("😀x");
        var w2text = string.Concat(w2.Render()[0].Select(x => x.Text));
        Check("代理对算一个宽字符", w2.CursorX == 3 && w2text.StartsWith("😀x", StringComparison.Ordinal),
            $"cursorX={w2.CursorX} text='{w2text}'");

        // SGR 扩展：斜体 / 删除线 / 上划线 / 隐藏
        var w3 = new VtScreen(10, 1);
        w3.Feed("\x1b[3mI\x1b[4mU\x1b[9mS\x1b[53mO\x1b[0m");
        var w3segs = w3.Render()[0];
        Check("SGR 斜体/下划线/删除线", w3segs[0].Italic && w3segs[1].Italic && w3segs[1].Underline
            && w3segs[2].Strike && w3segs[3].Overline,
            string.Join("|", w3segs.Select(x => $"{x.Text}:{x.Italic}/{x.Underline}/{x.Strike}/{x.Overline}")));

        // IL / DL / REP
        var w4 = new VtScreen(6, 3);
        w4.Feed("A\r\nB\r\nC\x1b[2;1H\x1b[L");
        Check("IL 插入行", RowText(w4, 0) == "A" && RowText(w4, 1) == "" && RowText(w4, 2) == "B",
            $"r0='{RowText(w4, 0)}' r1='{RowText(w4, 1)}' r2='{RowText(w4, 2)}'");
        w4.Feed("\x1b[2;1H\x1b[M");
        Check("DL 删除行", RowText(w4, 0) == "A" && RowText(w4, 1) == "B" && RowText(w4, 2) == "",
            $"r0='{RowText(w4, 0)}' r1='{RowText(w4, 1)}' r2='{RowText(w4, 2)}'");
        var w5 = new VtScreen(6, 1);
        w5.Feed("x\x1b[3b");
        Check("REP 重复字符", RowText(w5, 0) == "xxxx", $"r0='{RowText(w5, 0)}'");

        // 底行滚动
        var s4 = new VtScreen(10, 3);
        s4.Feed("L1\r\nL2\r\nL3\r\nL4");
        Check("底行上滚", RowText(s4, 0) == "L2" && RowText(s4, 2) == "L4",
            $"r0='{RowText(s4, 0)}' r2='{RowText(s4, 2)}'");

        // alternate screen 进出还原
        var s5 = new VtScreen(10, 3);
        s5.Feed("main");
        s5.Feed("\x1b[?1049h\x1b[HALT");
        Check("alt 进入", RowText(s5, 0) == "ALT", $"r0='{RowText(s5, 0)}'");
        s5.Feed("\x1b[?1049l");
        Check("alt 退出还原", RowText(s5, 0) == "main", $"r0='{RowText(s5, 0)}'");

        // DECSTBM 滚动区（区外行不动；区内上滚）
        var s6 = new VtScreen(10, 4);
        s6.Feed("TAIL\x1b[2;3r");            // 行0=TAIL；滚动区=行1..2；光标回 (0,0)
        s6.Feed("\x1b[2;1HAA\r\nBB");         // AA@1 BB@2
        s6.Feed("\x1b[2;1H\n\n\n");          // 在区内底部续滚 → AA 被滚出区
        Check("滚动区", RowText(s6, 0) == "TAIL" && RowText(s6, 1) == "" && RowText(s6, 3) == "",
            $"r0='{RowText(s6, 0)}' r1='{RowText(s6, 1)}' r3='{RowText(s6, 3)}'");

        // 256 色调色板抽样
        var (r7, g7, b7) = VtScreen.Palette(196);
        Check("调色板 196=红", r7 == 255 && g7 == 0 && b7 == 0, $"({r7},{g7},{b7})");
        var (gr, gg, gb) = VtScreen.Palette(255);
        Check("调色板 255=灰", gr == 238 && gg == 238 && gb == 238, $"({gr},{gg},{gb})");

        // 回滚历史（WT scrollback）：3 行屏喂 6 行 → 最早 3 行进历史，屏上剩 D/E/F。
        var s8 = new VtScreen(10, 3);
        s8.Feed("A\r\nB\r\nC\r\nD\r\nE\r\nF");
        string Hist(int i) => string.Concat(s8.RenderScrollbackRow(i).Select(s => s.Text)).Trim();
        Check("回滚历史行数", s8.ScrollbackCount == 3, $"count={s8.ScrollbackCount}");
        Check("回滚历史内容", Hist(0) == "A" && Hist(2) == "C", $"h0='{Hist(0)}' h2='{Hist(2)}'");
        Check("回滚后屏上剩末三行", RowText(s8, 0) == "D" && RowText(s8, 2) == "F",
            $"r0='{RowText(s8, 0)}' r2='{RowText(s8, 2)}'");
        s8.Reset();
        Check("Reset 清空历史", s8.ScrollbackCount == 0, $"count={s8.ScrollbackCount}");

        // alternate screen 的滚动不进主屏历史（vim 之类退出后不该污染 scrollback）。
        var s9 = new VtScreen(10, 3);
        s9.Feed("\x1b[?1049h" + string.Concat(Enumerable.Repeat("x\r\n", 6)));
        Check("alt 滚动不入历史", s9.ScrollbackCount == 0, $"count={s9.ScrollbackCount}");

        // 尺寸回流：Resize 保留内容、光标夹取、历史行补齐到新宽度。
        var s10 = new VtScreen(10, 3);
        s10.Feed("AAA\r\nBBB\r\nCCC");
        s10.Resize(20, 4);
        Check("Resize 保留内容", RowText(s10, 0) == "AAA" && RowText(s10, 2) == "CCC" && s10.Cols == 20 && s10.Rows == 4,
            $"r0='{RowText(s10, 0)}' r2='{RowText(s10, 2)}' {s10.Cols}x{s10.Rows}");
        var s11 = new VtScreen(10, 3);
        s11.Feed("A\r\nB\r\nC\r\nD");
        s11.Resize(16, 3);
        var hist = string.Concat(s11.RenderScrollbackRow(0).Select(x => x.Text)).Trim();
        Check("Resize 后历史可渲染", hist == "A", $"h0='{hist}'");
        s11.Resize(8, 2);
        // 缩小保留「最新」两行（xterm / VS Code 的 reflow 语义）；旧的按顶部裁剪会丢掉光标行。
        Check("缩小保留末屏", RowText(s11, 0) == "C" && RowText(s11, 1) == "D" && s11.Rows == 2,
            $"r0='{RowText(s11, 0)}' r1='{RowText(s11, 1)}' {s11.Cols}x{s11.Rows}");
    }
}
