using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Coax.Desktop.Services.Agent;

/// <summary>grep 命中行：工作区相对路径（<c>/</c> 分隔）+ 1 基行号 + 行文本（超 400 字符截断）。</summary>
public sealed record AgentGrepHit(string Path, int Line, string Text);

/// <summary>grep 执行结果；<see cref="ErrorCode"/> 为 null 表示成功。<see cref="Warning"/> 属于成功结果（例如回退到内置扫描器）。</summary>
public sealed record AgentGrepOutcome(IReadOnlyList<AgentGrepHit> Hits, bool Truncated,
    string Engine, string? Warning, string? ErrorCode, string? ErrorMessage)
{
    public static AgentGrepOutcome Fail(string engine, string code, string message, string? warning = null) =>
        new([], false, engine, warning, code, message);
}

/// <summary>
/// Agent 的 <c>grep</c> 检索实现：优先调用 ripgrep（<c>rg</c>），保证大仓库速度与 .gitignore 语义；
/// ripgrep 不可用时按 <see cref="EngineVariable"/> 回退到内置逐文件扫描器（行为与改造前一致）。
/// </summary>
/// <remarks>
/// 入参契约保持不变（工作区根 + pattern + glob + maxResults），结果按工作区相对路径返回。
/// 环境变量：<c>COAX_GREP_ENGINE=auto|rg|managed</c>（默认 auto）、<c>COAX_RG_PATH</c>（显式指定 rg 可执行文件）。
/// </remarks>
public static class AgentGrep
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    public const string EngineVariable = "COAX_GREP_ENGINE";
    public const string ExecutableVariable = "COAX_RG_PATH";
    public const string RipgrepEngine = "rg";
    public const string ManagedEngine = "managed";

    /// <summary>与改造前的内置扫描器一致跳过的目录；ripgrep 侧用 <c>--glob=!&lt;dir&gt;/</c> 表达。</summary>
    public static readonly string[] ExcludedDirectories = [".git", "bin", "obj", "node_modules", ".vs", "artifacts"];

    private const int MaxTextChars = 400;
    private const int MaxErrorChars = 512;
    private const string MaxFileSize = "8M";
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>按工作区根检索内容，返回命中行与截断标记。不抛未捕获异常（启动 rg 失败、退出码异常都折算成错误码）。</summary>
    public static async Task<AgentGrepOutcome> SearchAsync(string root, string pattern, string? glob,
        int maxResults, CancellationToken ct = default)
    {
        var limit = Math.Clamp(maxResults, 1, MaxLimit);
        var preference = (Environment.GetEnvironmentVariable(EngineVariable) ?? string.Empty).Trim().ToLowerInvariant();

        string? rgPath = null;
        string? locateError = null;
        if (preference != ManagedEngine) rgPath = RipgrepLocator.Resolve(out locateError);

        var engine = rgPath is not null ? RipgrepEngine : ManagedEngine;
        Regex regex;
        try
        {
            regex = new Regex(pattern, RegexOptions.Compiled, PatternTimeout);
        }
        catch (Exception ex)
        {
            return AgentGrepOutcome.Fail(engine, "PATTERN_INVALID", "正则无效：" + ex.Message);
        }

        if (rgPath is null)
        {
            if (preference == RipgrepEngine)
                return AgentGrepOutcome.Fail(RipgrepEngine, "GREP_RG_MISSING",
                    "未找到 ripgrep（rg）：" + (locateError ?? "PATH 与随包目录都没有 rg") +
                    "。设置 " + ExecutableVariable + " 指向 rg 可执行文件，或设置 " +
                    EngineVariable + "=managed 回退到内置扫描器");

            var warning = preference == ManagedEngine
                ? null
                : "未找到 ripgrep（rg），本次回退到内置扫描器（大仓库会明显变慢）：" +
                  (locateError ?? "PATH 与随包目录都没有 rg");
            return await ManagedAsync(root, regex, glob, limit, ct, warning).ConfigureAwait(false);
        }

        return await RipgrepAsync(rgPath, root, pattern, glob, limit, ct).ConfigureAwait(false);
    }

    // ───────────────────────────── ripgrep ─────────────────────────────

    private static async Task<AgentGrepOutcome> RipgrepAsync(string rgPath, string root, string pattern,
        string? glob, int limit, CancellationToken ct)
    {
        var realRoot = AgentPaths.RealRoot(root);
        if (realRoot is null)
            return AgentGrepOutcome.Fail(RipgrepEngine, "WORKSPACE_NOT_FOUND", "工作区目录无法解析：" + root);

        var psi = new ProcessStartInfo(rgPath)
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        // --json 给出结构化事件，避免 Windows 盘符 / 行内冒号与路径分隔冲突；--no-config 保证不受用户 rg 配置影响。
        psi.ArgumentList.Add("--json");
        psi.ArgumentList.Add("--no-config");
        // 与内置扫描器对齐：包含隐藏文件（.vscode / .github 等），但仍按 .gitignore 过滤。
        psi.ArgumentList.Add("--hidden");
        psi.ArgumentList.Add("--max-filesize=" + MaxFileSize);
        foreach (var dir in ExcludedDirectories)
        {
            psi.ArgumentList.Add("--glob");
            psi.ArgumentList.Add("!" + dir + "/");
        }
        if (!string.IsNullOrWhiteSpace(glob))
        {
            psi.ArgumentList.Add("--glob");
            psi.ArgumentList.Add(glob.Trim());
        }
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add(pattern);
        psi.ArgumentList.Add(".");

        Process? process;
        try
        {
            process = Process.Start(psi);
        }
        catch (Exception ex)
        {
            return AgentGrepOutcome.Fail(RipgrepEngine, "GREP_RG_FAILED", "启动 ripgrep 失败：" + ex.Message);
        }
        if (process is null)
            return AgentGrepOutcome.Fail(RipgrepEngine, "GREP_RG_FAILED", "启动 ripgrep 失败：" + rgPath);

        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        var hits = new List<AgentGrepHit>(Math.Min(limit, 16));
        var stopped = false;
        try
        {
            using var reader = new StreamReader(process.StandardOutput.BaseStream, new UTF8Encoding(false));
            while (true)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 取消按既有约定返回已收集的部分结果，不抛给工具层。
                    TryKill(process);
                    stopped = true;
                    break;
                }
                if (line is null) break;
                if (line.Length == 0) continue;
                if (TryParseMatch(line, root, realRoot, out var hit)) hits.Add(hit);
                // 达到上限立即结束，避免大结果集继续写管道 / 进内存。
                if (hits.Count >= limit)
                {
                    TryKill(process);
                    stopped = true;
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            TryKill(process);
            return AgentGrepOutcome.Fail(RipgrepEngine, "GREP_RG_FAILED", "读取 ripgrep 输出失败：" + ex.Message);
        }

        try
        {
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 进程已被终止或句柄失效：退出码不可信，下面只在未被主动终止时判读。
        }

        string stderr;
        try
        {
            stderr = TrimError(await stderrTask.ConfigureAwait(false));
        }
        catch (Exception)
        {
            stderr = string.Empty;
        }

        if (!stopped)
        {
            // rg：0 有命中 / 1 无命中 / 2 出错。
            if (process.ExitCode == 2)
                return AgentGrepOutcome.Fail(RipgrepEngine, "GREP_FAILED",
                    "ripgrep 退出码 2：" + (stderr.Length > 0 ? stderr : "未知错误"));
            if (process.ExitCode != 0 && process.ExitCode != 1)
                return AgentGrepOutcome.Fail(RipgrepEngine, "GREP_FAILED",
                    "ripgrep 退出码 " + process.ExitCode + (stderr.Length > 0 ? "：" + stderr : string.Empty));
        }

        var warning = !stopped && process.ExitCode == 0 && stderr.Length > 0 ? stderr : null;
        return new AgentGrepOutcome(hits, hits.Count >= limit, RipgrepEngine, warning, null, null);
    }

    internal static bool TryReadRipgrepMatch(JsonElement data, out string relative, out int lineNumber, out string text)
    {
        relative = "";
        lineNumber = 0;
        text = "";
        if (!data.TryGetProperty("path", out var pathNode) || !pathNode.TryGetProperty("text", out var pathText)) return false;
        relative = pathText.GetString() ?? "";
        if (string.IsNullOrEmpty(relative)) return false;
        if (!data.TryGetProperty("line_number", out var lineNode)) return false;
        lineNumber = lineNode.GetInt32();
        text = data.TryGetProperty("lines", out var lines) && lines.TryGetProperty("text", out var textNode)
            ? textNode.GetString() ?? string.Empty : string.Empty;
        text = text.TrimEnd('\n', '\r');
        return true;
    }

    /// <summary>把一行 rg <c>--json</c> 事件解析成命中行；非 match 事件 / 越界路径 / 非法 JSON 返回 false。</summary>
    private static bool TryParseMatch(string line, string root, string realRoot, out AgentGrepHit hit)
    {
        hit = null!;
        try
        {
            using var document = JsonDocument.Parse(line);
            var rootEvent = document.RootElement;
            if (!rootEvent.TryGetProperty("type", out var type) || type.GetString() != "match") return false;
            if (!rootEvent.TryGetProperty("data", out var data)) return false;

            if (!TryReadRipgrepMatch(data, out var relative, out var lineNumber, out var text)) return false;


            var full = Path.GetFullPath(Path.Combine(root, relative));
            // rg 只看工作区根；这里再按既有符号链接边界复核一次，越界命中直接丢弃。
            if (!AgentPaths.IsEntryInside(root, realRoot, full)) return false;

            hit = new AgentGrepHit(
                Path.GetRelativePath(root, full).Replace('\\', '/'),
                lineNumber,
                text.Length <= MaxTextChars ? text : text[..MaxTextChars] + "…");
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string TrimError(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var trimmed = text.Trim();
        return trimmed.Length <= MaxErrorChars ? trimmed : trimmed[..MaxErrorChars] + "…";
    }

    // ───────────────────────────── 内置扫描器（回退） ─────────────────────────────

    /// <summary>改造前的逐文件实现：保留给 <c>COAX_GREP_ENGINE=managed</c> 与 rg 缺失时的回退。</summary>
    private static async Task<AgentGrepOutcome> ManagedAsync(string root, Regex regex, string? glob,
        int limit, CancellationToken ct, string? warning)
    {
        var hits = new List<AgentGrepHit>();
        try
        {
            foreach (var file in EnumerateFiles(root, glob))
            {
                if (hits.Count >= limit) break;
                if (ct.IsCancellationRequested) break;
                FileInfo info;
                try { info = new FileInfo(file); } catch (Exception) { continue; }
                if (!info.Exists || info.Length > 8 * 1024 * 1024) continue;
                string text;
                try { text = File.ReadAllText(file, Encoding.UTF8); } catch (Exception) { continue; }
                var lines = text.Split('\n');
                for (var i = 0; i < lines.Length && hits.Count < limit; i++)
                {
                    if (!regex.IsMatch(lines[i])) continue;
                    hits.Add(new AgentGrepHit(
                        Path.GetRelativePath(root, file).Replace('\\', '/'),
                        i + 1,
                        lines[i].Length <= MaxTextChars ? lines[i] : lines[i][..MaxTextChars] + "…"));
                }
            }
            return new AgentGrepOutcome(hits, hits.Count >= limit, ManagedEngine, warning, null, null);
        }
        catch (Exception ex)
        {
            return AgentGrepOutcome.Fail(ManagedEngine, "GREP_FAILED", "搜索失败：" + ex.Message, warning);
        }
    }

    private static IEnumerable<string> EnumerateFiles(string root, string? glob)
    {
        // 根的真实路径只解析一次；每个目录项再按真实路径校验（§4.2 符号链接边界）。
        var realRoot = AgentPaths.RealRoot(root);
        if (realRoot is null) yield break;
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(dir); }
            catch (Exception) { continue; }
            foreach (var entry in entries)
            {
                if (!AgentPaths.IsEntryInside(root, realRoot, entry)) continue;
                if (Directory.Exists(entry))
                {
                    var name = Path.GetFileName(entry);
                    if (ExcludedDirectories.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                    stack.Push(entry);
                    continue;
                }
                if (!string.IsNullOrEmpty(glob) &&
                    !FileSystemName.MatchesSimpleExpression(glob, Path.GetFileName(entry), ignoreCase: true))
                    continue;
                yield return entry;
            }
        }
    }
}

/// <summary>
/// ripgrep 可执行文件定位：<c>COAX_RG_PATH</c> → 随包目录（应用目录 / tools / runtimes）→ PATH。
/// 找不到时返回 null 并给出已查过的位置说明，由调用方决定报错或回退。
/// </summary>
internal static class RipgrepLocator
{
    public static string? Resolve(out string? error)
    {
        error = null;
        var explicitPath = (Environment.GetEnvironmentVariable(AgentGrep.ExecutableVariable) ?? string.Empty)
            .Trim().Trim('"');
        if (explicitPath.Length > 0)
        {
            if (File.Exists(explicitPath)) return explicitPath;
            error = AgentGrep.ExecutableVariable + " 指向的文件不存在：" + explicitPath;
            return null;
        }

        foreach (var candidate in BundledCandidates())
        {
            if (File.Exists(candidate)) return candidate;
        }

        var executable = OperatingSystem.IsWindows() ? "rg.exe" : "rg";
        var searchPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in searchPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), executable);
                if (File.Exists(candidate)) return candidate;
            }
            catch (Exception)
            {
                // PATH 里有非法字符的目录项：跳过。
            }
        }

        error = "已查找 " + AgentGrep.ExecutableVariable + "、随包目录与 PATH，未找到 " + executable;
        return null;
    }

    private static IEnumerable<string> BundledCandidates()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = OperatingSystem.IsWindows() ? new[] { "rg.exe", "rg" } : new[] { "rg", "rg.exe" };
        var roots = new List<string> { AppContext.BaseDirectory };
        try
        {
            var processDir = Path.GetDirectoryName(Environment.ProcessPath);
            if (!string.IsNullOrEmpty(processDir)) roots.Add(processDir);
        }
        catch (Exception)
        {
            // 进程路径不可读：只用 AppContext.BaseDirectory。
        }
        string[] subdirectories = ["", "tools", Path.Combine("tools", "ripgrep"), Path.Combine("runtimes", "native")];
        foreach (var baseDir in roots)
        {
            foreach (var sub in subdirectories)
            {
                foreach (var name in names)
                {
                    string? candidate = null;
                    try
                    {
                        candidate = Path.GetFullPath(Path.Combine(baseDir, sub, name));
                    }
                    catch (Exception)
                    {
                        // 非法路径组合：跳过。
                    }
                    if (candidate is not null && seen.Add(candidate)) yield return candidate;
                }
            }
        }
    }
}
