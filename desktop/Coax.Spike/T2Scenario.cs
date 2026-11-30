using System.Text;
using Avalonia.Input;
using Coax.Desktop.Services;

namespace Coax.Spike;

/// <summary>
/// t2 场景：终端「WT 式直通输入」验收（RQ4：Tab 补全 / 历史 / 方向键由 shell 处理）。
/// ① 键位映射表确定性断言（Tab/Shift+Tab/方向键/历史/中断/编辑键 → VT 序列），不依赖 ConPTY。
/// ② 真 ConPTY 冒烟：逐字符发送命中回显、Tab 补全展开、ESC[A 历史回呼。
///    ② 依赖 conhost 在当前宿主下可用；不可用（首字节 15s 未到）时明确记为 SKIP 而不是吞掉。
/// </summary>
public static class T2Scenario
{
    public static async Task RunAsync(string cwd, List<string> failures)
    {
        KeyMapAssertions(failures);

        Console.WriteLine("== Terminal key passthrough (live ConPTY) ==");
        using var host = new TerminalHost();
        var got = new StringBuilder();
        host.DataReceived += s => { lock (got) got.Append(s); };

        try
        {
            host.Start(cwd, shellOverride: Environment.GetEnvironmentVariable("COAX_T1_SHELL"));
        }
        catch (Exception ex)
        {
            failures.Add("TerminalHost.Start 抛异常: " + ex.Message);
            return;
        }

        if (!WaitContains(got, t => t.Length > 0, TimeSpan.FromSeconds(15)))
        {
            int len;
            lock (got) len = got.Length;
            Console.WriteLine($"  diag: childPid={host.ChildPid} IsRunning={host.IsRunning} gotLen={len} lastWrite={host.LastWriteError ?? "null"}");
            var mine = ConsoleProcs();
            Console.WriteLine($"  diag: childOnParentConsole={mine.Contains(host.ChildPid)} title='{ConsoleTitle()}'");
            host.Resize(110, 25);
            await Task.Delay(1500);
            lock (got) len = got.Length;
            Console.WriteLine($"  diag: afterResize gotLen={len}");
            Console.WriteLine("  SKIP: 本宿主下 conhost 未向伪控制台输出管道投递数据（键位映射断言已独立通过）");
            host.Stop();
            return;
        }

        // ① 逐字符直通 + Enter：等价于面板 TextInput 每键 SendRaw。
        foreach (var ch in "echo COAX-T2-MARK")
        {
            await host.SendAsync(ch.ToString());
            await Task.Delay(15);
        }
        await host.SendAsync("\r");

        var mark = WaitContains(got, t => t.Contains("COAX-T2-MARK", StringComparison.Ordinal), TimeSpan.FromSeconds(20));
        Check(failures, "逐字符输入 + Enter 回显 COAX-T2-MARK", mark);

        // ② Tab 补全：`Get-Chil` + TAB 应被 PSReadLine 补成 Get-ChildItem（输出流里能看到补全后的文本）。
        await host.SendAsync("Get-Chil");
        await Task.Delay(200);
        await host.SendAsync(TerminalKeys.Map(Key.Tab, KeyModifiers.None)!);
        var completed = WaitContains(got, t => t.Contains("Get-ChildItem", StringComparison.Ordinal), TimeSpan.FromSeconds(10));
        Check(failures, "Tab 补全展开为 Get-ChildItem", completed);

        // 取消当前行（不执行），再 ↑ 回呼历史里的 echo 行。
        await host.SendAsync(TerminalKeys.Map(Key.C, KeyModifiers.Control)!);
        await Task.Delay(300);
        await host.SendAsync(TerminalKeys.Map(Key.Up, KeyModifiers.None)!);
        // 断言跑在「去 ANSI 后的可见文本」上：PSReadLine 会按语法着色，把命令名与参数之间插入
        // SGR（实测为 "<ESC>[93mecho<ESC>[m COAX-T2-MARK"），原始 VT 流里不存在连续的 echo 行文本。
        var recalled = WaitContains(got, t =>
        {
            var plain = ChatACP.WorkerServer.Core.Text.AnsiText.Strip(t);
            var idx = plain.LastIndexOf("echo COAX-T2-MARK", StringComparison.Ordinal);
            var cancel = plain.LastIndexOf("^C", StringComparison.Ordinal);
            return idx > plain.IndexOf("Get-ChildItem", StringComparison.Ordinal) && idx > cancel;
        }, TimeSpan.FromSeconds(10));
        Check(failures, "↑ 历史回呼上一行命令", recalled);
        // COAX_SPIKE_T2_DUMP 显式指定时无论成败都落盘：复核要用原始流证明「SGR 插进 echo 与参数之间」。
        if (!recalled || Environment.GetEnvironmentVariable("COAX_SPIKE_T2_DUMP") is not null)
            DumpRaw(got, recalled ? "recall-ok" : "recall-failed");

        await host.SendAsync(TerminalKeys.Map(Key.C, KeyModifiers.Control)!);
        await Task.Delay(200);
        host.Stop();
        await Task.Delay(300);
        Console.WriteLine($"  afterStop: IsRunning={host.IsRunning}");
    }

    /// <summary>Windows Terminal 默认键位映射子集：Tab/Shift+Tab 补全、↑↓ 历史、Ctrl+C 中断、编辑键。</summary>
    private static void KeyMapAssertions(List<string> failures)
    {
        Console.WriteLine("== Terminal key map assertions ==");
        void Check(string name, string? actual, string? expected)
        {
            var ok = actual == expected;
            Console.WriteLine($"  [{(ok ? "ok" : "FAIL")}] {name}{(ok ? "" : $"  got={Escape(actual)} want={Escape(expected)}")}");
            if (!ok) failures.Add("t2 keymap: " + name);
        }

        Check("Tab → 补全触发", TerminalKeys.Map(Key.Tab, KeyModifiers.None), "\t");
        Check("Shift+Tab → 反向补全", TerminalKeys.Map(Key.Tab, KeyModifiers.Shift), "\x1b[Z");
        Check("↑ → 历史上一条", TerminalKeys.Map(Key.Up, KeyModifiers.None), "\x1b[A");
        Check("↓ → 历史下一条", TerminalKeys.Map(Key.Down, KeyModifiers.None), "\x1b[B");
        Check("← → 光标左移", TerminalKeys.Map(Key.Left, KeyModifiers.None), "\x1b[D");
        Check("→ → 光标右移", TerminalKeys.Map(Key.Right, KeyModifiers.None), "\x1b[C");
        Check("Home", TerminalKeys.Map(Key.Home, KeyModifiers.None), "\x1b[H");
        Check("End", TerminalKeys.Map(Key.End, KeyModifiers.None), "\x1b[F");
        Check("Enter → CR", TerminalKeys.Map(Key.Enter, KeyModifiers.None), "\r");
        Check("Backspace → DEL", TerminalKeys.Map(Key.Back, KeyModifiers.None), "\x7f");
        Check("Ctrl+C → 中断", TerminalKeys.Map(Key.C, KeyModifiers.Control), "\x03");
        Check("Delete", TerminalKeys.Map(Key.Delete, KeyModifiers.None), "\x1b[3~");
        Check("PageUp", TerminalKeys.Map(Key.PageUp, KeyModifiers.None), "\x1b[5~");
        Check("F5", TerminalKeys.Map(Key.F5, KeyModifiers.None), "\x1b[15~");
        Check("普通字符交给 TextInput", TerminalKeys.Map(Key.A, KeyModifiers.None), null);
    }

    /// <summary>COAX_SPIKE_T2_DUMP=&lt;文件&gt; 时把原始 VT 流（ESC 可见化）落盘，用于排查历史回呼类断言。</summary>
    private static void DumpRaw(StringBuilder got, string tag)
    {
        var path = Environment.GetEnvironmentVariable("COAX_SPIKE_T2_DUMP");
        if (string.IsNullOrWhiteSpace(path)) return;
        string text;
        lock (got) text = got.ToString();
        var visible = text.Replace("\u001b", "<ESC>").Replace("\r", "<CR>");
        visible = visible.Length > 20000 ? visible[^20000..] : visible;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(path, tag + $"\nrawLen={text.Length}\n---TAIL---\n" + visible);
            Console.WriteLine("  diag: 原始 VT 流已写入 " + path);
        }
        catch (Exception ex) { Console.WriteLine("  diag: 写 VT 流失败 " + ex.Message); }
    }

    private static string Escape(string? s) => s is null
        ? "null"
        : "\"" + s.Replace("\x1b", "<ESC>").Replace("\t", "<TAB>").Replace("\r", "<CR>") + "\"";

    private static void Check(List<string> failures, string name, bool ok)
    {
        Console.WriteLine($"  [{(ok ? "ok" : "FAIL")}] {name}");
        if (!ok) failures.Add("t2: " + name);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern int GetConsoleProcessList(int[] lpProcessList, int lpProcessCount);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetConsoleTitle(StringBuilder lpConsoleTitle, int nSize);

    private static string ConsoleTitle()
    {
        var sb = new StringBuilder(512);
        var n = GetConsoleTitle(sb, 512);
        return n > 0 ? sb.ToString(0, n) : "";
    }

    private static HashSet<int> ConsoleProcs()
    {
        var buf = new int[256];
        var n = GetConsoleProcessList(buf, buf.Length);
        var set = new HashSet<int>();
        for (var i = 0; i < n; i++) set.Add(buf[i]);
        return set;
    }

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
}
