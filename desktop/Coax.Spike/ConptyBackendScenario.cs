using Coax.Desktop.Services;

namespace Coax.Spike;

/// <summary>
/// ConPTY backend selection probe (plan R0 / D2): which implementation is in use, and why.
/// Run with no env var (default dll, falls back when the bundled dll is absent) and with
/// <c>COAX_CONPTY=system</c> (forces kernel32).
/// </summary>
public static class ConptyBackendScenario
{
    public static void Run(List<string> failures)
    {
        Console.WriteLine("=== scenario terminal-conpty: ConPTY backend ===");
        Console.WriteLine($"COAX_CONPTY : {Environment.GetEnvironmentVariable("COAX_CONPTY") ?? "<unset>"}");
        Console.WriteLine($"app dir     : {AppContext.BaseDirectory}");
        Console.WriteLine($"backend     : {ConPtyApi.Backend}");
        Console.WriteLine($"detail      : {ConPtyApi.Detail}");
        Console.WriteLine($"diagnostics : {ConPtyApi.Diagnostics}");

        var mode = Environment.GetEnvironmentVariable("COAX_CONPTY");
        if (string.Equals(mode, "system", StringComparison.OrdinalIgnoreCase) && ConPtyApi.Backend != "system")
            failures.Add("terminal-conpty: COAX_CONPTY=system did not select kernel32");
        if (ConPtyApi.Backend is not ("dll" or "system"))
            failures.Add($"terminal-conpty: unexpected backend '{ConPtyApi.Backend}'");
        if (string.IsNullOrWhiteSpace(ConPtyApi.Detail))
            failures.Add("terminal-conpty: empty backend detail");
        if (ConPtyApi.HasEnhancements != ConPtyApi.Detail.Contains("enh=", StringComparison.Ordinal))
            failures.Add("terminal-conpty: enhancement flag disagrees with detail");
        if (ConPtyApi.Backend == "dll" &&
            !(ConPtyApi.Detail.Contains("clear", StringComparison.Ordinal) &&
              ConPtyApi.Detail.Contains("release", StringComparison.Ordinal) &&
              ConPtyApi.Detail.Contains("showhide", StringComparison.Ordinal) &&
              ConPtyApi.Detail.Contains("reparent", StringComparison.Ordinal)))
            failures.Add("terminal-conpty: bundled dll is missing an enhancement export");

        // 增强入口的实际调用：起一条 PTY，Clear / ShowHide 必须返回 S_OK。
        using var host = new TerminalHost();
        try
        {
            host.Start(new TerminalStartOptions
            {
                Cwd = Path.GetTempPath(), ShellPath = "cmd.exe", ShellArgs = "/k", Columns = 40, Rows = 12,
            });
            var hpc = host.PseudoConsoleHandle;
            var clear = hpc == IntPtr.Zero ? -1 : ConPtyApi.Clear(hpc);
            var hide = hpc == IntPtr.Zero ? -1 : ConPtyApi.SetVisible(hpc, false);
            var show = hpc == IntPtr.Zero ? -1 : ConPtyApi.SetVisible(hpc, true);
            Console.WriteLine($"enh calls  : hpc=0x{hpc.ToInt64():X} clear={clear} hide={hide} show={show}");
            if (hpc != IntPtr.Zero && clear != 0)
                failures.Add($"terminal-conpty: ConptyClearPseudoConsole returned {clear}");
            if (hpc != IntPtr.Zero && (hide != 0 || show != 0))
                failures.Add($"terminal-conpty: ConptyShowHidePseudoConsole returned {hide}/{show}");
        }
        catch (Exception ex)
        {
            failures.Add("terminal-conpty: enhancement call failed: " + ex.GetType().Name + ": " + ex.Message);
        }
        Console.WriteLine();
    }
}
