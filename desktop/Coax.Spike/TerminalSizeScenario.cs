using System.Text;
using System.Text.RegularExpressions;
using Coax.Desktop.Services;

namespace Coax.Spike;

/// <summary>
/// terminal-size：ConPTY 客户端读到的控制台尺寸必须等于创建 / resize 时给的行列数。
/// 回归点：<c>ResizePseudoConsole</c> 的 <c>COORD</c> 按值传。写成 <c>ref</c> 会把指针当尺寸
/// （实测 0x70D755B8 → 21944x28887），子进程按两万列布局：grok 单帧涨到几十 MB、
/// 坐标全在 40x34 网格之外，界面表现为「输入 grok 后内容消失」。
/// </summary>
public static class TerminalSizeScenario
{
    public static void Run(string cwd, List<string> failures)
    {
        Console.WriteLine("=== 场景 terminal-size：ConPTY 客户端的控制台尺寸 ===");
        Console.WriteLine($"backend : {ConPtyApi.Diagnostics}");
        Check(cwd, failures, "create", 100, 30, "mode con", null);
        Check(cwd, failures, "resize", 100, 30, "ping -n 6 127.0.0.1 >nul & mode con", (60, 20));
        Check(cwd, failures, "narrow", 120, 30, "ping -n 6 127.0.0.1 >nul & mode con", (40, 34));
    }

    private static void Check(string cwd, List<string> failures, string label, int cols, int rows,
        string cmd, (int Cols, int Rows)? resizeTo)
    {
        using var host = new TerminalHost();
        var sb = new StringBuilder();
        var gate = new object();
        var exited = new ManualResetEventSlim();
        host.DataReceived += text => { lock (gate) sb.Append(text); };
        host.Exited += _ => exited.Set();
        try
        {
            host.Start(new TerminalStartOptions
            {
                Cwd = cwd,
                ShellPath = "cmd.exe",
                ShellArgs = "/c " + cmd,
                Columns = cols,
                Rows = rows,
            });
        }
        catch (Exception ex)
        {
            failures.Add($"terminal-size: {label} Start 抛异常: {ex.GetType().Name}: {ex.Message}");
            return;
        }

        var resizeHr = 0;
        if (resizeTo is { } target)
        {
            // 等 cmd 起来再改尺寸，确保 resize 落在运行中的伪控制台上。
            Thread.Sleep(1200);
            host.Resize(target.Cols, target.Rows);
            resizeHr = host.LastResizeHr;
        }

        exited.Wait(TimeSpan.FromSeconds(15));
        Thread.Sleep(200);
        string text;
        lock (gate) text = sb.ToString();

        var wantCols = resizeTo?.Cols ?? cols;
        var wantRows = resizeTo?.Rows ?? rows;
        var seenCols = Number(text, "Columns:");
        var seenRows = Number(text, "Lines:");
        var sizeOk = seenCols == wantCols && seenRows == wantRows;
        var hrOk = resizeTo is null || resizeHr == 0;
        Console.WriteLine($"  {label,-7}: client={seenCols}x{seenRows} want={wantCols}x{wantRows} " +
                          $"resizeHr=0x{resizeHr:X8} {(sizeOk && hrOk ? "ok" : "MISMATCH")}");
        if (!sizeOk)
            failures.Add($"terminal-size: {label} 客户端读到 {seenCols}x{seenRows}，期望 {wantCols}x{wantRows}");
        if (!hrOk)
            failures.Add($"terminal-size: {label} ResizePseudoConsole 返回 0x{resizeHr:X8}，期望 S_OK");
    }

    private static int Number(string text, string label)
    {
        var m = Regex.Match(text, Regex.Escape(label) + @"\s*(\d+)");
        return m.Success && int.TryParse(m.Groups[1].Value, out var value) ? value : -1;
    }
}
