using System.Diagnostics;
using System.Text;
using Coax.Desktop.Services;

namespace Coax.Spike;

/// <summary>
/// terminal-echo：复现「连续键入到第 N 个字符后屏上文本消失」。
/// 同时看两份证据：ConPTY 原始输出（shell 有没有回显）与 <see cref="VtScreen"/> 解析后的文本
/// （我们的 VT 网格有没有把回显留住）。窄网格（48 列）用于复现「提示符 + 输入跨行折行」。
/// </summary>
public static class TerminalEchoScenario
{
    private const string Typing = "coax-echo-probe-0123456789-abcdefghijklmnopqrstuvwxyz";

    public static async Task RunAsync(string cwd, List<string> failures)
    {
        Console.WriteLine("=== 场景 terminal-echo：ConPTY 回显 + VtScreen 折行 ===");
        Console.WriteLine($"backend : {ConPtyApi.Diagnostics}");
        using var host = new TerminalHost();
        var log = new StringBuilder();
        var gate = new object();
        var screen = new VtScreen(120, 30);
        host.DataReceived += s =>
        {
            lock (gate)
            {
                log.Append(s);
                screen.Feed(s);
            }
        };
        try
        {
            host.Start(cwd);
        }
        catch (Exception ex)
        {
            failures.Add("terminal-echo: TerminalHost.Start 抛异常: " + ex.Message);
            return;
        }
        if (!await WaitAsync(() => Len(log) > 0, 15000))
        {
            failures.Add("terminal-echo: 15s 内无首字节");
            return;
        }

        // 应用里终端被布局压到 48 列；同样的折行条件在无窗口环境复现。
        const int cols = 48, rows = 30;
        host.Resize(cols, rows);
        lock (gate) screen.Resize(cols, rows);
        await Task.Delay(400);

        await host.SendAsync("Write-Output COAX-ECHO-READY\r");
        if (!await WaitAsync(() => Parsed(screen, gate).Contains("COAX-ECHO-READY", StringComparison.Ordinal), 15000))
        {
            failures.Add("terminal-echo: ready 握手未进 VtScreen");
            return;
        }
        Console.WriteLine($"  ready : ok  grid={cols}x{rows}");

        var typed = "";
        var stalledAt = -1;
        for (var i = 0; i < Typing.Length; i++)
        {
            typed += Typing[i];
            await host.SendAsync(Typing[i].ToString());
            var clock = Stopwatch.StartNew();
            // 输入行跨行时 VtScreen 的文本在折点带换行；比较的是字符序列，先去掉换行。
            var ok = await WaitAsync(
                () => Parsed(screen, gate).Replace("\n", "").Contains(typed, StringComparison.Ordinal), 1500);
            if (!ok)
            {
                stalledAt = i;
                Console.WriteLine($"  stall : i={i} typedLen={typed.Length} waitMs={clock.ElapsedMilliseconds} " +
                                  $"rawEcho={Tail(log).Contains(typed, StringComparison.Ordinal)} " +
                                  $"writeErr={host.LastWriteError ?? "null"}");
                lock (gate)
                {
                    Console.WriteLine($"  screen: cols={screen.Cols} rows={screen.Rows} " +
                                      $"scrollback={screen.ScrollbackCount}");
                    var text = ScreenText(screen);
                    Console.WriteLine($"  parsedLen={text.Length} parsedHasTyped={text.Contains(typed)}");
                    DumpRows(screen);
                }
                DumpTail(log);
                break;
            }
            await Task.Delay(25);
        }
        Console.WriteLine($"  result : echoed={stalledAt < 0}/{Typing.Length} stalledAt={stalledAt}");
        if (stalledAt >= 0)
            failures.Add($"terminal-echo: 第 {stalledAt} 个字符后屏上文本消失（rawEcho 见上）");
        host.Stop();
        await Task.Delay(300);
    }

    private static string Parsed(VtScreen screen, object gate)
    {
        lock (gate) return ScreenText(screen);
    }

    private static string ScreenText(VtScreen screen)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < screen.ScrollbackCount; i++)
            sb.Append(string.Concat(screen.RenderScrollbackRow(i).Select(s => s.Text))).Append('\n');
        foreach (var row in screen.Render())
            sb.Append(string.Concat(row.Select(s => s.Text))).Append('\n');
        return sb.ToString();
    }

    private static void DumpRows(VtScreen screen)
    {
        var rows = screen.Render();
        for (var y = 0; y < rows.Count; y++)
        {
            var text = string.Concat(rows[y].Select(s => s.Text)).TrimEnd();
            if (text.Length > 0) Console.WriteLine($"  row[{y,2}] '{text}'");
        }
    }

    private static int Len(StringBuilder sb) { lock (sb) return sb.Length; }

    private static string Tail(StringBuilder sb)
    {
        lock (sb)
        {
            var s = sb.ToString();
            return s.Length <= 4000 ? s : s[^4000..];
        }
    }

    private static void DumpTail(StringBuilder sb)
    {
        var tail = Tail(sb).Replace("\x1b", "<E>").Replace("\r", "<CR>").Replace("\n", "<LF>");
        Console.WriteLine("  raw-tail: " + tail[^Math.Min(600, tail.Length)..]);
    }

    private static async Task<bool> WaitAsync(Func<bool> pred, int timeoutMs)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            if (pred()) return true;
            await Task.Delay(10);
        }
        return pred();
    }
}
