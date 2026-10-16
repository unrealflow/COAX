using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services;

/// <summary>一条来自 <c>.vscode/tasks.json</c> 的任务定义（对齐 VS Code Task 的常用字段）。</summary>
public sealed record TaskDefinition(string Label, string Type, string? Command, IReadOnlyList<string> Args, string? Cwd, string? Group);

/// <summary>任务执行结果；<see cref="Output"/> 已合并 stdout 与 stderr。</summary>
public sealed record TaskRunResult(bool Ok, int? ExitCode, string Output, string? Error, long DurationMs);

/// <summary>
/// <c>.vscode/tasks.json</c> 解析与执行（替代 <c>vscode.tasks.fetchTasks</c>）。
/// tasks.json 是 JSONC：容忍 <c>//</c>、<c>/* */</c> 注释与尾逗号（自研清理器，不引第三方包）。
/// </summary>
public sealed class TaskRunner
{
    private const int TimeoutMs = 10 * 60 * 1000;

    private readonly string _root;
    private readonly Action<string>? _log;

    public TaskRunner(string workspaceRoot, Action<string>? log = null)
    {
        _root = workspaceRoot;
        _log = log;
    }

    /// <summary>解析 <c>&lt;ws&gt;/.vscode/tasks.json</c>；文件缺失或损坏时返回空列表。</summary>
    public IReadOnlyList<TaskDefinition> List()
    {
        var path = Path.Combine(_root, ".vscode", "tasks.json");
        if (!File.Exists(path)) return [];

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(StripJsonc(File.ReadAllText(path))) as JsonObject;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[tasks] tasks.json 解析失败：{ex.GetType().Name}");
            return [];
        }

        if (root?["tasks"] is not JsonArray tasks) return [];

        var result = new List<TaskDefinition>();
        foreach (var item in tasks)
        {
            if (item is not JsonObject o) continue;
            var label = Str(o, "label");
            if (string.IsNullOrWhiteSpace(label)) continue;

            var options = o["options"] as JsonObject;
            result.Add(new TaskDefinition(
                label,
                Str(o, "type") ?? "shell",
                Str(o, "command"),
                StringArray(o["args"]),
                options is null ? null : Str(options, "cwd"),
                GroupOf(o["group"])));
        }
        return result;
    }

    /// <summary>按 label 执行；未找到或类型不支持时返回 <c>Ok=false</c>。</summary>
    public async Task<TaskRunResult> RunAsync(string label, CancellationToken ct = default)
    {
        var all = List();
        var def = all.FirstOrDefault(t => string.Equals(t.Label, label, StringComparison.Ordinal))
                  ?? all.FirstOrDefault(t => string.Equals(t.Label, label, StringComparison.OrdinalIgnoreCase));
        if (def is null)
            return new TaskRunResult(false, null, "", $"未找到任务：{label}", 0);

        var type = def.Type.ToLowerInvariant();
        if (type is "shell" or "process")
        {
            if (string.IsNullOrWhiteSpace(def.Command))
                return new TaskRunResult(false, null, "", $"任务 {label} 缺少 command", 0);
            return await ExecuteAsync(def.Command!, def.Args, def.Cwd, type == "shell", ct).ConfigureAwait(false);
        }

        return new TaskRunResult(false, null, "", $"不支持的任务类型：{def.Type}（仅支持 shell / process）", 0);
    }

    /// <summary>直接执行一条 shell 命令（不查 tasks.json）。</summary>
    public Task<TaskRunResult> RunCommandAsync(string command, string? cwd = null, CancellationToken ct = default) =>
        ExecuteAsync(command, [], cwd, useShell: true, ct);

    private async Task<TaskRunResult> ExecuteAsync(string command, IReadOnlyList<string> args, string? cwd,
        bool useShell, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(command))
            return new TaskRunResult(false, null, "", "command 为空", 0);

        var workDir = ResolveCwd(cwd);
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        if (useShell)
        {
            psi.FileName = OperatingSystem.IsWindows()
                ? Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe"
                : "/bin/sh";
            var line = ComposeCommandLine(command, args);
            if (OperatingSystem.IsWindows())
            {
                // ArgumentList 让 CreateProcess 负责转义，整条命令行作为 /c 的单个参数。
                psi.ArgumentList.Add("/d");
                psi.ArgumentList.Add("/s");
                psi.ArgumentList.Add("/c");
                psi.ArgumentList.Add(line);
            }
            else
            {
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(line);
            }
        }
        else
        {
            psi.FileName = command;
            foreach (var a in args) psi.ArgumentList.Add(a);
        }

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            sw.Stop();
            _log?.Invoke($"[tasks] 启动失败：{ex.GetType().Name}（{Path.GetFileName(command)}）");
            return new TaskRunResult(false, null, "", $"启动失败：{ex.Message}", sw.ElapsedMilliseconds);
        }

        var outTask = process.StandardOutput.ReadToEndAsync();
        var errTask = process.StandardError.ReadToEndAsync();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeoutMs);

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = true;
            try { process.Kill(true); } catch (Exception) { /* 已退出 */ }
        }

        var stdout = await SafeAsync(outTask).ConfigureAwait(false);
        var stderr = await SafeAsync(errTask).ConfigureAwait(false);
        var merged = Merge(stdout, stderr);
        sw.Stop();

        if (timedOut)
        {
            var reason = ct.IsCancellationRequested ? "已取消" : $"任务超时（{TimeoutMs / 60000} 分钟）";
            _log?.Invoke($"[tasks] {reason}：{command}");
            return new TaskRunResult(false, null, merged, reason, sw.ElapsedMilliseconds);
        }

        var code = process.ExitCode;
        _log?.Invoke($"[tasks] exit={code} ({sw.ElapsedMilliseconds}ms)：{command}");
        return new TaskRunResult(code == 0, code, merged, null, sw.ElapsedMilliseconds);
    }

    private string ResolveCwd(string? cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd)) return _root;
        var resolved = cwd.Replace("${workspaceFolder}", _root).Replace("${workspaceRoot}", _root);
        try
        {
            var abs = Path.IsPathRooted(resolved) ? resolved : Path.Combine(_root, resolved);
            abs = Path.GetFullPath(abs);
            return Directory.Exists(abs) ? abs : _root;
        }
        catch (Exception)
        {
            return _root;
        }
    }

    private static string ComposeCommandLine(string command, IReadOnlyList<string> args) =>
        args.Count == 0 ? command : command + " " + string.Join(' ', args.Select(QuoteShellArg));

    private static string QuoteShellArg(string arg)
    {
        if (arg.Length == 0) return "\"\"";
        return arg.Any(char.IsWhiteSpace) || arg.Contains('"')
            ? "\"" + arg.Replace("\"", "\\\"") + "\""
            : arg;
    }

    private static string Merge(string stdout, string stderr)
    {
        if (stderr.Length == 0) return stdout;
        if (stdout.Length == 0) return stderr;
        return stdout.EndsWith('\n') ? stdout + stderr : stdout + "\n" + stderr;
    }

    private static async Task<string> SafeAsync(Task<string> task)
    {
        try { return await task.ConfigureAwait(false); }
        catch (Exception) { return ""; }
    }

    /// <summary>JSONC 清理：字符串感知地去掉注释与尾逗号（一行状态机，不引第三方包）。</summary>
    private static string StripJsonc(string text)
    {
        var sb = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '"')
            {
                sb.Append(c);
                i++;
                while (i < text.Length)
                {
                    var d = text[i];
                    sb.Append(d);
                    i++;
                    if (d == '\\' && i < text.Length) { sb.Append(text[i]); i++; continue; }
                    if (d == '"') break;
                }
                continue;
            }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                i += 2;
                while (i < text.Length && text[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                i = Math.Min(i + 2, text.Length);
                continue;
            }
            if (c == ',')
            {
                var j = i + 1;
                while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
                if (j < text.Length && (text[j] == '}' || text[j] == ']')) { i++; continue; }
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    private static string? GroupOf(JsonNode? group) => group switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonObject o => Str(o, "kind"),
        _ => null,
    };

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static IReadOnlyList<string> StringArray(JsonNode? node) =>
        node is JsonArray arr
            ? [.. arr.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : "").Where(s => s.Length > 0)]
            : [];
}
