using System.Diagnostics;
using System.Text;

namespace Coax.Spike;

/// <summary>
/// 终端控件形态验收（设计文档 §9.3）：拉起桌面端在静默取证模式下跑
/// <c>COAX_PROBE_TERM_PARITY=1</c>，读回 <c>parity.txt</c> 并汇总 PASS / FAIL / N/A。
/// 桌面端窗口被挪到屏外、不进任务栏、不抢前台；本场景不注入鼠标。
/// </summary>
public static class TerminalControlParityScenario
{
    public static async Task RunAsync(string cwd, List<string> failures)
    {
        Console.WriteLine("=== scenario terminal-control-parity: Iciclecreek 终端控件验收 ===");

        var exe = FindDesktopExe();
        if (exe is null)
        {
            Console.WriteLine("desktop exe : <not found>");
            failures.Add("terminal-control-parity: probe build of Coax.Desktop.exe not found; run pwsh -File scripts/agent/probe.ps1 build first");
            return;
        }

        var dir = Path.Combine(Path.GetTempPath(), "coax-parity-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        Console.WriteLine($"desktop exe : {exe}");
        Console.WriteLine($"evidence    : {dir}");

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = cwd,
        };
        foreach (var arg in new[] { "--mock", "--cwd", cwd, "--shot", dir, "--shot-wait", "1", "--shot-quiet", "--shot-exit" })
            psi.ArgumentList.Add(arg);
        psi.Environment["COAX_PROBE_TERM_PARITY"] = "1";
        psi.Environment["CHATACP_HOME"] = Path.Combine(dir, "home");

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            failures.Add("terminal-control-parity: failed to start Coax.Desktop.exe");
            return;
        }

        var exited = proc.WaitForExit(180_000);
        if (!exited)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* 已退出 */ }
            failures.Add("terminal-control-parity: desktop probe timed out after 180s");
            return;
        }
        Console.WriteLine($"exit code   : {proc.ExitCode}");

        var report = Path.Combine(dir, "parity.txt");
        if (!File.Exists(report))
        {
            failures.Add($"terminal-control-parity: parity.txt missing (exit={proc.ExitCode})");
            return;
        }

        var pass = 0;
        var fail = 0;
        var na = 0;
        foreach (var line in File.ReadAllLines(report))
        {
            Console.WriteLine("  " + line);
            if (line.Contains(" => PASS", StringComparison.Ordinal)) pass++;
            else if (line.Contains(" => FAIL", StringComparison.Ordinal)) { fail++; failures.Add("terminal-control-parity: " + line); }
            else if (line.Contains(" => N/A", StringComparison.Ordinal)) na++;
        }
        Console.WriteLine($"summary     : pass={pass} fail={fail} n/a={na}");

        if (proc.ExitCode != 0)
            failures.Add($"terminal-control-parity: desktop exited with {proc.ExitCode}");
        if (pass < 10)
            failures.Add($"terminal-control-parity: only {pass} automated checks passed");
    }

    private static string? FindDesktopExe()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new List<string>();
        // U-01：取证链路只在 COAX_PROBE 构建内，优先取 probe.ps1 build 产出的探针影子产物。
        for (var dir = new DirectoryInfo(baseDir); dir is not null; dir = dir.Parent)
        {
            if (!File.Exists(Path.Combine(dir.FullName, "desktop", "Coax.Desktop", "Coax.Desktop.csproj"))) continue;
            candidates.Add(Path.Combine(dir.FullName, "artifacts", "probe", "bin", "Coax.Desktop.exe"));
            break;
        }
        candidates.Add(Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "Coax.Desktop", "bin", "Release", "net10.0", "Coax.Desktop.exe")));
        candidates.Add(Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "Coax.Desktop", "bin", "Debug", "net10.0", "Coax.Desktop.exe")));
        candidates.Add(Path.Combine(baseDir, "Coax.Desktop.exe"));
        return candidates.FirstOrDefault(path => File.Exists(path) && IsProbeBuild(path));
    }

    /// <summary>与 run.ps1 同口径：ProbeBuildMarker 只在 -Probe（COAX_PROBE）构建的 Coax.Desktop.dll 里编译。</summary>
    private static bool IsProbeBuild(string exePath)
    {
        var dll = Path.ChangeExtension(exePath, ".dll");
        if (!File.Exists(dll)) return false;
        var text = Encoding.UTF8.GetString(File.ReadAllBytes(dll));
        return text.Contains("ProbeBuildMarker", StringComparison.Ordinal);
    }
}
