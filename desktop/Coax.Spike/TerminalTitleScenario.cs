using System.Text;
using Coax.Desktop.Services;

namespace Coax.Spike;

/// <summary>
/// 终端条目命名验收（用户反馈：气泡条目是裸 id / 固定序号）：
/// <list type="number">
/// <item><see cref="TerminalTitleFormatter"/> 的四档取值（OSC 标题 / 命令行 / cwd 使用描述 / 序号兜底）
/// 与截断、清洗规则；</item>
/// <item><see cref="VtScreen"/> 对 <c>OSC 0</c> / <c>OSC 2</c> 标题的解析（含 BEL / ST 两种终止符、
/// 被数据块拆开的半个序列、<c>OSC 1</c> 与非标题 OSC 不得误判）；</item>
/// <item><c>OSC 7</c> / ConEmu <c>OSC 9;9</c> 上报的 cwd；</item>
/// <item><see cref="Osc133Parser"/> 对前台命令行的上报（E / D 标记）。</item>
/// </list>
/// 对标依据：ChatACP <c>src/acp-module/bridge/terminal.ts</c>（49ea2a0）<c>POOL_NAME</c> :160、
/// <c>shellNameFor</c> :675-688、<c>createTerminal({name})</c> :1095-1097。
/// </summary>
internal static class TerminalTitleScenario
{
    public static void Run(List<string> failures)
    {
        Console.WriteLine("=== 场景 termtitle：终端条目命名（ChatACP 使用描述）===");
        FormatterTable(failures);
        OscTitleParsing(failures);
        OscWorkingDirectory(failures);
        OscDoesNotLeakIntoGrid(failures);
        PassthroughThroughOsc133(failures);
        ForegroundCommandFromOsc133(failures);
        Console.WriteLine();
    }

    private static void FormatterTable(List<string> failures)
    {
        var longTitle = new string('长', 60);
        var rows = new (string Label, TerminalTitleInput Input, string Expect)[]
        {
            ("仅 OSC 标题", new(Title: "npm run build"), "npm run build"),
            ("仅命令行", new(Command: "dotnet test"), "dotnet test"),
            ("标题优先于命令行", new(Title: "vim README.md", Command: "dotnet test"), "vim README.md"),
            ("通用标题让位", new(Title: "Windows PowerShell", Cwd: @"C:\repo", Root: @"C:\repo"), "终端"),
            ("无标题无命令行·根目录", new(Cwd: @"C:\repo", Root: @"C:\repo"), "终端"),
            ("无标题无命令行·子目录", new(Cwd: @"C:\repo\desktop\Coax.Desktop", Root: @"C:\repo"),
                @"终端 · desktop\Coax.Desktop"),
            ("根目录之外·末级目录", new(Cwd: @"C:\tmp"), "终端 · tmp"),
            ("序号兜底", new(Index: 3), "终端 3"),
            ("前缀可换", new(Index: 2, Prefix: "Shell"), "Shell 2"),
            ("标题含 ANSI", new(Title: "\u001b[32m构建\u001b[0m"), "构建"),
            ("超长标题截断", new(Title: longTitle), new string('长', 31) + "…"),
            ("命令折叠空白", new(Command: "  npm\n\trun   build  "), "npm run build"),
        };

        foreach (var (label, input, expect) in rows)
        {
            var got = TerminalTitleFormatter.Format(input);
            var ok = string.Equals(got, expect, StringComparison.Ordinal);
            Console.WriteLine($"  [TITLE-FMT] {label,-22} -> '{Compact(got)}'  expect='{Compact(expect)}' {(ok ? "PASS" : "FAIL")}");
            if (!ok) failures.Add($"termtitle: {label} got '{Compact(got)}' expect '{Compact(expect)}'");
        }

        var truncated = TerminalTitleFormatter.Format(new(Title: longTitle));
        Check(failures, "FMT-TRUNC-LEN", truncated.Length == TerminalTitleFormatter.DefaultMaxLength,
            $"len={truncated.Length} max={TerminalTitleFormatter.DefaultMaxLength}");
        Check(failures, "FMT-TRUNC-ELLIPSIS", truncated.EndsWith('…'), $"tail='{truncated[^1]}'");
        Console.WriteLine();
    }

    private static void OscTitleParsing(List<string> failures)
    {
        // 1) OSC 0 + BEL
        var screen = new VtScreen(60, 6);
        var fired = new List<string>();
        screen.TitleChanged += fired.Add;
        screen.Feed("\u001b]0;npm run build\a");
        Check(failures, "OSC0-BEL", screen.Title == "npm run build", $"title='{screen.Title}'");
        Check(failures, "OSC0-EVENT", fired.Count == 1 && fired[0] == "npm run build", $"fired={fired.Count}");

        // 2) OSC 2 + ST（ESC \），且被数据块拆成两半
        screen.Feed("\u001b]2;docker: bui");
        Check(failures, "OSC2-SPLIT-PENDING", screen.Title == "npm run build",
            $"半截序列不应改标题，当前='{screen.Title}'");
        screen.Feed("ld\u001b\\");
        Check(failures, "OSC2-SPLIT-ST", screen.Title == "docker: build", $"title='{screen.Title}'");

        // 3) OSC 1（图标名）不得当作标题
        screen.Feed("\u001b]1;icon-name\a");
        Check(failures, "OSC1-IGNORED", screen.Title == "docker: build", $"title='{screen.Title}'");

        // 4) 空标题不覆盖上一次
        screen.Feed("\u001b]0;\a");
        Check(failures, "OSC0-EMPTY-KEEP", screen.Title == "docker: build", $"title='{screen.Title}'");

        // 5) 重复相同标题不重复发事件
        var before = fired.Count;
        screen.Feed("\u001b]2;docker: build\a");
        Check(failures, "OSC-DEDUPE", fired.Count == before, $"fired+={fired.Count - before}");
        Console.WriteLine();
    }

    private static void OscWorkingDirectory(List<string> failures)
    {
        var screen = new VtScreen(60, 6);
        var seen = new List<string>();
        screen.WorkingDirectoryChanged += seen.Add;

        screen.Feed("\u001b]7;file://host/C:/work/src\a");
        Check(failures, "OSC7-FILE-URI", screen.WorkingDirectory == @"C:\work\src",
            $"cwd='{screen.WorkingDirectory}'");

        screen.Feed("\u001b]9;9;D:\\repo\\sub\a");
        Check(failures, "OSC9-9-CONEMU", screen.WorkingDirectory == @"D:\repo\sub",
            $"cwd='{screen.WorkingDirectory}'");

        screen.Feed("\u001b]9;12;构建完成\a");
        Check(failures, "OSC9-NOTIFY-IGNORED", screen.WorkingDirectory == @"D:\repo\sub",
            $"其它 9;n 不应改 cwd，当前='{screen.WorkingDirectory}'");
        Check(failures, "OSC-CWD-EVENTS", seen.Count == 2, $"events={seen.Count}");
        Console.WriteLine();
    }

    private static void OscDoesNotLeakIntoGrid(List<string> failures)
    {
        var screen = new VtScreen(40, 4);
        screen.Feed("A\u001b]0;标题\aB\r\n");
        var row0 = RowText(screen, 0);
        Check(failures, "OSC-NOT-IN-GRID", row0.StartsWith("AB", StringComparison.Ordinal),
            $"row0='{row0.TrimEnd()}'");
        Check(failures, "OSC-NOT-IN-GRID-TITLE", screen.Title == "标题", $"title='{screen.Title}'");
        Console.WriteLine();
    }

    /// <summary>
    /// 真实链路顺序：ConPTY 原始块 → <see cref="Osc133Parser.Push"/>（剥 133）→ <see cref="VtScreen.Feed"/>。
    /// 标题 OSC 必须原样穿过解析器，且与 133 标记混在同一块、被拆到两块时都不能丢。
    /// </summary>
    private static void PassthroughThroughOsc133(List<string> failures)
    {
        var parser = new Osc133Parser();
        var screen = new VtScreen(60, 6);

        var e64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("ls -la"));
        // 第一块：133 A + 提示符 + 标题 OSC 的前半截
        var chunk1 = $"\u001b]133;A\aPS> \u0001\u001b]0;coax live ti";
        var chunk2 = $"tle\a\u001b]133;E;{e64}\a";

        foreach (var chunk in new[] { chunk1, chunk2 })
        {
            var feed = parser.Push(chunk);
            if (feed.Length > 0) screen.Feed(feed);
        }

        Check(failures, "PIPE-TITLE", screen.Title == "coax live title", $"title='{screen.Title}'");
        Check(failures, "PIPE-COMMAND", parser.ForegroundCommand == "ls -la",
            $"cmd='{parser.ForegroundCommand}'");
        Check(failures, "PIPE-GRID", RowText(screen, 0).StartsWith("PS> ", StringComparison.Ordinal),
            $"row0='{RowText(screen, 0).TrimEnd()}'");
        Check(failures, "PIPE-NO-ESCAPE-IN-GRID",
            !RowText(screen, 0).Contains('\u001b') && !RowText(screen, 0).Contains("0;coax"),
            $"row0='{RowText(screen, 0).TrimEnd()}'");
        Console.WriteLine();
    }

    private static void ForegroundCommandFromOsc133(List<string> failures)
    {
        var parser = new Osc133Parser();
        var fired = new List<string>();
        parser.CommandChanged += fired.Add;

        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("npm test"));
        var feed = parser.Push($"\u001b]133;A\aPS> \u0001\u001b]133;E;{b64}\a");
        Check(failures, "OSC133-COMMAND", parser.ForegroundCommand == "npm test",
            $"cmd='{parser.ForegroundCommand}'");
        Check(failures, "OSC133-STRIPPED", !feed.Contains("133;E", StringComparison.Ordinal),
            $"feed='{Compact(feed)}'");
        Check(failures, "OSC133-EVENT", fired.Count == 1 && fired[0] == "npm test", $"events={fired.Count}");
        Check(failures, "OSC133-VERSION", parser.CommandVersion == 1, $"v={parser.CommandVersion}");

        // 同一条命令再次上报（D 标记带同一条命令行）不重复发事件。
        var d64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("npm test"));
        parser.Push($"\u001b]133;D;0;{d64}\a");
        Check(failures, "OSC133-DEDUPE", fired.Count == 1, $"events={fired.Count}");

        // 命令名直接进格式化：条目名跟着命令走。
        var name = TerminalTitleFormatter.Format(new TerminalTitleInput(Command: parser.ForegroundCommand));
        Check(failures, "OSC133-TO-TITLE", name == "npm test", $"name='{name}'");
        Console.WriteLine();
    }

    private static string RowText(VtScreen screen, int row)
    {
        var rows = screen.Render();
        return row < rows.Count ? string.Concat(rows[row].Select(s => s.Text)) : "";
    }

    private static void Check(List<string> failures, string id, bool ok, string detail)
    {
        Console.WriteLine($"  [{id}] {(ok ? "PASS" : "FAIL")} {detail}");
        if (!ok) failures.Add($"termtitle: {id} {detail}");
    }

    private static string Compact(string s)
    {
        var flat = s.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
        return flat.Length <= 60 ? flat : flat[..60] + "…";
    }
}
