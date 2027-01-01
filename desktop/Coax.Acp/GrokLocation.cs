using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Coax.Acp;

/// <summary>
/// Grok CLI 与 <c>~/.grok</c> 状态目录的定位。
/// 实测：<c>~/.grok/bin/grok.exe</c> 是原生 PE（不依赖 Node）；npm 垫片只在 PATH 解析兜底时出现。
/// </summary>
public static class GrokLocation
{
    private const int InstallTimeoutMs = 15 * 60 * 1000;
    private const int InstallOutputTailMax = 1200;
    private static readonly SemaphoreSlim InstallGate = new(1, 1);

    public static string GrokHome => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grok");

    public static string SessionsRoot => Path.Combine(GrokHome, "sessions");

    private static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    /// <summary>解析 grok 可执行文件：<c>~/.grok/bin</c> → PATH；找不到返回 null。</summary>
    public static string? TryResolveExecutable()
    {
        var local = Path.Combine(GrokHome, "bin", IsWindows ? "grok.exe" : "grok");
        if (File.Exists(local)) return local;
        return FindOnPath(IsWindows ? "grok.exe" : "grok");
    }

    /// <summary>解析 grok 可执行文件：<c>~/.grok/bin</c> → PATH。</summary>
    public static string ResolveExecutable() =>
        TryResolveExecutable() ?? throw new FileNotFoundException(
            "grok executable not found; looked in " + Path.Combine(GrokHome, "bin") + " and PATH");

    /// <summary>
    /// 确保默认 Grok 会话有可用的 grok：缺失时按官方安装脚本自动安装并重新解析。
    /// 单飞执行（多个会话同时启动只装一次），安装器输出经日志回调给出英文进度。
    /// 显式 ExecutablePath 与 CommandOverride（kimi / codex 等预设）不走这里。
    /// </summary>
    public static async Task<string> EnsureExecutableAsync(Action<string>? log, CancellationToken ct = default)
    {
        if (TryResolveExecutable() is { } existing) return existing;

        await InstallGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (TryResolveExecutable() is { } raced) return raced;

            log?.Invoke("[grok] not found; installing Grok CLI via official installer...");
            var result = await RunInstallerAsync(log, ct).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                var message = "[grok] installer failed (exit=" + result.ExitCode + ")"
                    + (result.Output.Length > 0 ? ": " + result.Output : "");
                log?.Invoke(message);
                throw new InvalidOperationException(message);
            }

            if (TryResolveExecutable() is not { } resolved)
            {
                var message = "[grok] installer finished but grok executable is still missing; looked in "
                    + Path.Combine(GrokHome, "bin") + " and PATH"
                    + (result.Output.Length > 0 ? "; installer output tail: " + result.Output : "");
                log?.Invoke(message);
                throw new InvalidOperationException(message);
            }

            log?.Invoke("[grok] installed at " + resolved);
            return resolved;
        }
        finally
        {
            InstallGate.Release();
        }
    }

    private sealed record InstallerResult(int ExitCode, string Output);

    private static async Task<InstallerResult> RunInstallerAsync(Action<string>? log, CancellationToken ct)
    {
        var psi = BuildInstallerStartInfo();
        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            var message = "[grok] failed to start official installer: " + ex.Message;
            log?.Invoke(message);
            throw new InvalidOperationException(message, ex);
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(InstallTimeoutMs);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* 退出竞态 */ }
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch { /* 已退出或仍在收尾 */ }
            var timeoutOutput = CombineTail(await DrainAsync(stdoutTask).ConfigureAwait(false),
                await DrainAsync(stderrTask).ConfigureAwait(false));
            var message = "[grok] installer timed out after " + (InstallTimeoutMs / 1000) + "s"
                + (timeoutOutput.Length > 0 ? ": " + timeoutOutput : "");
            log?.Invoke(message);
            throw new InvalidOperationException(message);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* 退出竞态 */ }
            throw;
        }

        var output = CombineTail(await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
        return new InstallerResult(process.ExitCode, output);
    }

    private static ProcessStartInfo BuildInstallerStartInfo()
    {
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (IsWindows)
        {
            psi.FileName = ResolveWindowsShell();
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add("irm https://x.ai/cli/install.ps1 | iex");
        }
        else
        {
            psi.FileName = "/bin/bash";
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("curl -fsSL https://x.ai/cli/install.sh | bash");
        }
        return psi;
    }

    private static string ResolveWindowsShell()
    {
        var systemRoot = Environment.GetEnvironmentVariable("SystemRoot");
        if (string.IsNullOrWhiteSpace(systemRoot))
            systemRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrWhiteSpace(systemRoot))
        {
            var windowsPowerShell = Path.Combine(
                systemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
            if (File.Exists(windowsPowerShell)) return windowsPowerShell;
        }
        return FindOnPath("pwsh.exe") ?? "powershell.exe";
    }

    private static string? FindOnPath(string fileName)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var raw in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = raw.Trim().Trim('"');
            if (dir.Length == 0) continue;
            string candidate;
            try { candidate = Path.Combine(dir, fileName); }
            catch (ArgumentException) { continue; }
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static async Task<string> DrainAsync(Task<string> readTask)
    {
        try { return await readTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch { return ""; }
    }

    private static string CombineTail(string stdout, string stderr)
    {
        var combined = (stdout.TrimEnd() + "\n" + stderr.TrimEnd()).Trim();
        return combined.Length > InstallOutputTailMax ? combined[^InstallOutputTailMax..] : combined;
    }

    /// <summary>
    /// 会话目录名 = cwd 的逐字符 %-编码（大写 hex，非 unreserved 一律编码）。
    /// 实测 <c>D:\SDK\hive</c> 会以 <c>D%3A%2FSDK%2Fhive</c> 出现，说明分隔符也参与编码，
    /// 因此定位时按磁盘实际目录名扫描，不按单一编码反推。
    /// </summary>
    public static string EncodeCwd(string cwd)
    {
        var sb = new System.Text.StringBuilder(cwd.Length * 2);
        foreach (var ch in cwd)
        {
            if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9')
                || ch == '-' || ch == '_' || ch == '.' || ch == '~')
                sb.Append(ch);
            else
                sb.Append('%').Append(((int)ch).ToString("X2"));
        }
        return sb.ToString();
    }

    /// <summary>按 cwd 找会话根目录；编码变体（<c>%5C</c> / <c>%2F</c>）都存在时返回全部命中。</summary>
    public static IReadOnlyList<string> FindCwdSessionDirs(string cwd)
    {
        var root = SessionsRoot;
        if (!Directory.Exists(root)) return [];

        var encoded = EncodeCwd(cwd);
        var hits = new List<string>();
        var exact = Path.Combine(root, encoded);
        if (Directory.Exists(exact)) hits.Add(exact);

        // 分隔符变体：同一 cwd 可能以 %2F 形式落盘。
        var slashVariant = EncodeCwd(cwd.Replace('\\', '/'));
        var variant = Path.Combine(root, slashVariant);
        if (!string.Equals(slashVariant, encoded, StringComparison.Ordinal) && Directory.Exists(variant))
            hits.Add(variant);

        if (hits.Count == 0)
        {
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var name = Path.GetFileName(dir);
                if (name.Contains('%') && string.Equals(DecodeCwd(name), cwd, StringComparison.OrdinalIgnoreCase))
                    hits.Add(dir);
            }
        }
        return hits;
    }

    /// <summary>定位某个会话目录（扫全部 cwd 变体）。</summary>
    public static string? FindSessionDir(string cwd, string sessionId)
    {
        foreach (var parent in FindCwdSessionDirs(cwd))
        {
            var dir = Path.Combine(parent, sessionId);
            if (Directory.Exists(dir)) return dir;
        }
        var global = Path.Combine(SessionsRoot, sessionId);
        return Directory.Exists(global) ? global : null;
    }

    public static string DecodeCwd(string encoded)
    {
        var sb = new System.Text.StringBuilder(encoded.Length);
        for (var i = 0; i < encoded.Length; i++)
        {
            if (encoded[i] == '%' && i + 2 < encoded.Length
                && int.TryParse(encoded.AsSpan(i + 1, 2), System.Globalization.NumberStyles.HexNumber, null, out var code))
            {
                sb.Append((char)code);
                i += 2;
            }
            else
            {
                sb.Append(encoded[i]);
            }
        }
        return sb.ToString();
    }

    /// <summary>CLI 版本（<c>grok --version</c>），用于启动探测与版本漂移降级（风险 §9-1）。</summary>
    public static string? TryGetVersion(string executable, int timeoutMs = 15_000)
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = executable,
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null) return null;
            var text = p.StandardOutput.ReadToEnd().Trim();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return null; }
            return text.Length > 0 ? text : null;
        }
        catch
        {
            return null;
        }
    }
}
