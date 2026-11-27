using System.Text;
using Coax.Desktop.Services;

namespace Coax.Spike;

/// <summary>
/// 真实 ConPTY 里跑一个 TUI（默认 <c>grok</c>），把终端收到的原始 VT 流原样落盘：
/// 用来区分「TUI 自己没画」与「宿主/渲染把画面丢了」。默认写 <c>%TEMP%\coax-tui-dump.txt</c>，
/// 可用 <c>COAX_TUI_DUMP</c> 指定路径，<c>COAX_TUI_CMD</c> 换程序，<c>COAX_TUI_SECONDS</c> 改采集时长。
/// </summary>
public static class TerminalTuiScenario
{
    public static void Run(string cwd, List<string> failures)
    {
        var cmd = Environment.GetEnvironmentVariable("COAX_TUI_CMD");
        if (string.IsNullOrWhiteSpace(cmd)) cmd = "grok";
        var seconds = int.TryParse(Environment.GetEnvironmentVariable("COAX_TUI_SECONDS"), out var s) && s > 0
            ? s
            : 10;
        var dump = Environment.GetEnvironmentVariable("COAX_TUI_DUMP");
        if (string.IsNullOrWhiteSpace(dump)) dump = Path.Combine(Path.GetTempPath(), "coax-tui-dump.txt");

        Console.WriteLine($"=== scenario terminal-tui: {cmd}（{seconds}s，真实 ConPTY） ===");
        var sb = new StringBuilder();
        using var host = new TerminalHost();
        // 可选：当宿主型终端（VS Code / Windows Terminal 同款），把 TUI 发出的终端查询逐条应答，
        // 验证「查询没人回」是否是卡住首帧的原因。查询清单见 RespondTo()。
        var respond = Environment.GetEnvironmentVariable("COAX_TUI_RESPOND") == "1";
        var answered = new HashSet<string>(StringComparer.Ordinal);
        // 可选：看到输出里的 DA1 查询（<c>ESC[c</c>）就立刻应答一次，验证
        // 「ConPTY/TUI 的终端能力探测没收到回复」是否是卡住首帧的原因。
        var answer = Environment.GetEnvironmentVariable("COAX_TUI_ANSWER") == "1";
        var da1Answered = 0;
        host.DataReceived += text =>
        {
            lock (sb) sb.Append(text);
            if (respond) RespondTo(text, answered, host);
            if (answer && Volatile.Read(ref da1Answered) == 0 && text.Contains("\u001b[c", StringComparison.Ordinal)
                && Interlocked.Exchange(ref da1Answered, 1) == 0)
            {
                Console.WriteLine("answering DA1");
                _ = Task.Run(async () =>
                {
                    await Task.Delay(30);
                    await host.SendAsync("\u001b[?1;2c");
                });
            }
        };
        var exited = -1;
        host.Exited += code => exited = code;
        try
        {
            host.Start(new TerminalStartOptions
            {
                Cwd = cwd,
                ShellPath = "cmd.exe",
                ShellArgs = "/c " + cmd,
                Columns = 100,
                Rows = 30,
            });
        }
        catch (Exception ex)
        {
            failures.Add("terminal-tui: start failed: " + ex.GetType().Name + ": " + ex.Message);
            return;
        }

        var deadline = Environment.TickCount64 + seconds * 1000L;
        // 可选：立刻回一次 DA1（<c>COAX_TUI_DA1=1</c>），验证「终端没应答导致 TUI 卡首帧」。
        if (Environment.GetEnvironmentVariable("COAX_TUI_DA1") == "1")
        {
            Thread.Sleep(120);
            host.SendAsync("\u001b[?1;2c");
            Console.WriteLine("sent DA1 reply");
        }
        // 可选：起 TUI 后发一次按键（默认不发）。用来验证「TUI 等首个输入事件才画首帧」。
        var keyText = Environment.GetEnvironmentVariable("COAX_TUI_SENDKEY");
        var keyAt = Environment.TickCount64 + 4000;
        var keySent = string.IsNullOrEmpty(keyText);
        // 可选：起 TUI 后改一次 PTY 尺寸（COAX_TUI_RESIZE=120x40），验证「等 resize 事件才画首帧」。
        var resizeSpec = Environment.GetEnvironmentVariable("COAX_TUI_RESIZE");
        var resized = string.IsNullOrWhiteSpace(resizeSpec);
        while (Environment.TickCount64 < deadline)
        {
            Thread.Sleep(200);
            if (!keySent && Environment.TickCount64 >= keyAt)
            {
                keySent = true;
                host.SendAsync(keyText!);
                Console.WriteLine($"sent key: '{keyText}'");
            }
            if (!resized && Environment.TickCount64 >= keyAt)
            {
                resized = true;
                var parts = resizeSpec!.Split('x');
                if (parts.Length == 2 && int.TryParse(parts[0], out var cols) &&
                    int.TryParse(parts[1], out var rows))
                {
                    host.Resize(cols, rows);
                    Console.WriteLine($"resize: {cols}x{rows}");
                }
            }
            int len;
            lock (sb) len = sb.Length;
            if (exited >= 0 && len > 0) { Thread.Sleep(600); break; }
        }

        string text;
        lock (sb) text = sb.ToString();
        var visible = text.Replace("\u001b", "<ESC>");
        File.WriteAllText(dump, visible);
        var alt = text.Contains("\u001b[?1049h", StringComparison.Ordinal);
        var ink = 0;
        foreach (var ch in text)
            if (ch is not (' ' or '\r' or '\n' or '\u001b')) ink++;
        Console.WriteLine($"dump        : {dump}");
        Console.WriteLine($"chars={text.Length} altScreen={alt} exited={exited} nonEscapeChars={ink}");
        Console.WriteLine("--- head 600 ---");
        Console.WriteLine(visible.Length <= 600 ? visible : visible[..600]);
        Console.WriteLine("--- tail 600 ---");
        Console.WriteLine(visible.Length <= 600 ? "" : visible[^600..]);
        Console.WriteLine();
        if (ink < 50)
            failures.Add("terminal-tui: TUI 在真实 ConPTY 里没有画出可读内容");
    }

    // 现代宿主型终端会应答的查询（VS Code / Windows Terminal 均有）。顺序：长查询在前，避免前缀互相吞掉。
    private static readonly (string Query, string Reply)[] TerminalQueries =
    {
        ("\u001b[>q", "\u001bP>|Coax(1.0)\u001b\\"),
        ("\u001b[>c", "\u001b[>0;10;1c"),
        ("\u001b[?u", "\u001b[?0u"),
        ("\u001b[18t", "\u001b[8;30;100t"),
        ("\u001b[14t", "\u001b[4;480;1200t"),
        ("\u001b[6n", "\u001b[1;1R"),
        ("\u001b[c", "\u001b[?1;2c"),
    };

    private static void RespondTo(string text, HashSet<string> answered, TerminalHost host)
    {
        foreach (var (query, reply) in TerminalQueries)
        {
            if (!text.Contains(query, StringComparison.Ordinal)) continue;
            lock (answered)
            {
                if (!answered.Add(query)) continue;
            }
            Console.WriteLine($"reply {query.Replace("\u001b", "ESC")} -> {reply.Replace("\u001b", "ESC")}");
            _ = Task.Run(async () =>
            {
                await Task.Delay(20);
                await host.SendAsync(reply);
            });
        }
    }
}
