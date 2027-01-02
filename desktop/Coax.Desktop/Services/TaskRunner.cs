using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services;

/// <summary>一条来自 <c>.vscode/tasks.json</c> 的任务定义（对齐 VS Code Task 的常用字段）。</summary>
public sealed record TaskDefinition(
    string Label,
    string Type,
    string? Command,
    IReadOnlyList<string> Args,
    string? Cwd,
    string? Group,
    IReadOnlyDictionary<string, string> Env,
    IReadOnlyList<string> DependsOn,
    string? ShellExecutable);

/// <summary>任务执行结果；<see cref="Output"/> 已合并 stdout 与 stderr。</summary>
/// <param name="LogPath">验证日志 <c>.vscode/.wci/validation/last.log</c>（仅 <see cref="TaskRunOptions.LogLabel"/> 非空时写）。</param>
public sealed record TaskRunResult(
    bool Ok, int? ExitCode, string Output, string? Error, long DurationMs, string? LogPath = null);

/// <summary>一次执行的预算：超时与日志上限（Alignment：<c>chatacp.validation.timeoutMs/maxLogBytes</c>）。</summary>
/// <param name="InputText">喂给脚本的正文（Primary 输出）；非空时走 stdin + 临时文件 + 环境变量三路。</param>
/// <param name="InputLabel">临时输入文件名标签（默认 input）。</param>
/// <param name="ExtraEnv">额外环境变量（如 <c>CHATACP_TURN_ID</c>）。</param>
/// <param name="LogLabel">非空时把输出写成 <c>.vscode/.wci/validation/&lt;label&gt;-&lt;ts&gt;.log</c> 与 <c>last.log</c>。</param>
public sealed record TaskRunOptions(
    int TimeoutMs = 600_000, int MaxLogBytes = 0,
    string? InputText = null, string? InputLabel = null,
    IReadOnlyDictionary<string, string>? ExtraEnv = null, string? LogLabel = null)
{
    public static TaskRunOptions Default { get; } = new();
}

/// <summary>
/// <c>.vscode/tasks.json</c> 解析与执行（替代 <c>vscode.tasks.fetchTasks</c>）。
/// tasks.json 是 JSONC：容忍 <c>//</c>、<c>/* */</c> 注释与尾逗号（自研清理器，不引第三方包）。
/// </summary>
public sealed class TaskRunner
{
    /// <summary>Windows 环境块上限 32767；留余量，超过只走文件与 stdin（对齐 ChatACP 8 KiB）。</summary>
    private const int InlineInputMaxBytes = 8 * 1024;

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
        string? text;
        try
        {
            text = WorkspaceStore.ReadAllText(path);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[tasks] tasks.json 读取失败：{ex.GetType().Name}");
            return [];
        }
        if (string.IsNullOrEmpty(text)) return [];

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(StripJsonc(text)) as JsonObject;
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
                CommandOf(o["command"]),
                StringArray(o["args"]),
                options is null ? null : Str(options, "cwd"),
                GroupOf(o["group"]),
                EnvOf(options?["env"]),
                StringArray(o["dependsOn"]),
                (options?["shell"] as JsonObject) is { } shell ? Str(shell, "executable") : null));
        }
        return result;
    }

    /// <summary>VS Code 允许 <c>command</c> 写成 <c>{"value":"…","quoting":"…"}</c>。</summary>
    private static string? CommandOf(JsonNode? node) => node switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonObject o => Str(o, "value"),
        _ => null,
    };

    private static IReadOnlyDictionary<string, string> EnvOf(JsonNode? node)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (node is JsonObject map)
        {
            foreach (var kv in map)
                if (kv.Value is JsonValue v && v.TryGetValue<string>(out var s)) env[kv.Key] = s;
        }
        return env;
    }

    /// <summary>按 label 执行；未找到或类型不支持时返回 <c>Ok=false</c>。</summary>
    public Task<TaskRunResult> RunAsync(string label, CancellationToken ct = default) =>
        RunAsync(label, TaskRunOptions.Default, ct);

    /// <summary>带预算执行：<paramref name="options"/> 控制超时与日志上限。</summary>
    public Task<TaskRunResult> RunAsync(string label, TaskRunOptions options, CancellationToken ct = default) =>
        RunAsync(label, options, new HashSet<string>(StringComparer.OrdinalIgnoreCase), ct);

    private async Task<TaskRunResult> RunAsync(string label, TaskRunOptions options, HashSet<string> chain,
        CancellationToken ct)
    {
        var all = List();
        var def = all.FirstOrDefault(t => string.Equals(t.Label, label, StringComparison.Ordinal))
                  ?? all.FirstOrDefault(t => string.Equals(t.Label, label, StringComparison.OrdinalIgnoreCase));
        if (def is null)
            return new TaskRunResult(false, null, "", $"未找到任务：{label}", 0);

        // VS Code dependsOn：按声明顺序先跑前置任务；前置失败即中止，环由 chain 截断。
        foreach (var dependency in def.DependsOn)
        {
            if (!chain.Add(dependency)) continue;
            var prior = await RunAsync(dependency, options, chain, ct).ConfigureAwait(false);
            if (!prior.Ok)
                return new TaskRunResult(false, prior.ExitCode, prior.Output,
                    $"前置任务 {dependency} 失败：{prior.Error}", prior.DurationMs);
        }

        var type = def.Type.ToLowerInvariant();
        if (type is "shell" or "process")
        {
            if (string.IsNullOrWhiteSpace(def.Command))
                return new TaskRunResult(false, null, "", $"任务 {label} 缺少 command", 0);
            var command = Expand(def.Command!, def.Env);
            var args = def.Args.Select(a => Expand(a, def.Env)).ToList();
            var cwd = def.Cwd is null ? null : Expand(def.Cwd, def.Env);
            return await ExecuteAsync(command, args, cwd, type == "shell", def.Env, def.ShellExecutable,
                options, ct).ConfigureAwait(false);
        }

        return new TaskRunResult(false, null, "", $"不支持的任务类型：{def.Type}（仅支持 shell / process）", 0);
    }

    /// <summary>直接执行一条 shell 命令（不查 tasks.json）。</summary>
    public Task<TaskRunResult> RunCommandAsync(string command, string? cwd = null, CancellationToken ct = default) =>
        ExecuteAsync(command, [], cwd, useShell: true, null, null, TaskRunOptions.Default, ct);

    /// <summary>直接执行命令并带预算（Validation 的 <c>source=script</c> 走这里）。</summary>
    public Task<TaskRunResult> RunCommandAsync(string command, TaskRunOptions options, string? cwd = null,
        CancellationToken ct = default) =>
        ExecuteAsync(command, [], cwd, useShell: true, null, null, options, ct);

    /// <summary>
    /// 整条命令就是一个 PowerShell 脚本路径（<c>.ps1</c> / <c>.psm1</c>，可带引号）时，
    /// 包成 <c>powershell.exe -NoProfile -ExecutionPolicy Bypass -File &lt;绝对路径&gt;</c>；
    /// 其它形状（带参数、非脚本、非 Windows）原样返回。cron 与 turn 两条自动化路径共用此处。
    /// </summary>
    /// <param name="baseDir">相对脚本路径的基准目录（执行时的工作目录）；空则用进程当前目录。</param>
    public static string WrapPowerShellScript(string command, string? baseDir = null)
    {
        var raw = command.Trim();
        if (raw.Length == 0) return command;
        var path = Unquote(raw);
        if (!path.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
            && !path.EndsWith(".psm1", StringComparison.OrdinalIgnoreCase))
        {
            return command;
        }
        // 未加引号却含空白 = 多 token 命令（如 `powershell -File x.ps1`），不猜参数归属。
        if (path == raw && raw.Any(char.IsWhiteSpace)) return command;

        string full;
        try
        {
            var basis = string.IsNullOrWhiteSpace(baseDir) ? Directory.GetCurrentDirectory() : baseDir;
            full = Path.GetFullPath(path, basis);
        }
        catch (Exception)
        {
            return command;
        }
        // powershell.exe 不在 PATH 时 Process.Start 会抛 Win32Exception，调用方据此落 Ok=false 与错误日志，
        // 不会重现 cmd 直接执行 .ps1 时的 exit 0 假成功。
        var quoted = full.Any(char.IsWhiteSpace) || full.IndexOfAny(['&', '|', '<', '>', '^', '(', ')']) >= 0
            ? "\"" + full + "\""
            : full;
        return "powershell.exe -NoProfile -ExecutionPolicy Bypass -File " + quoted;
    }

    private static string Unquote(string value) =>
        value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\''))
            ? value[1..^1]
            : value;

    private async Task<TaskRunResult> ExecuteAsync(string command, IReadOnlyList<string> args, string? cwd,
        bool useShell, IReadOnlyDictionary<string, string>? env, string? shellExecutable,
        TaskRunOptions options, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(command))
            return new TaskRunResult(false, null, "", "command 为空", 0);

        var timeoutMs = options.TimeoutMs > 0 ? options.TimeoutMs : TaskRunOptions.Default.TimeoutMs;
        var workDir = ResolveCwd(cwd);
        // Windows 上 .ps1 交给 cmd 会被文件关联另起进程：stdin 与 CHATACP_* 环境变量丢失，
        // cmd 自身仍以 0 退出（自动化作业被误判成功）。统一包一层 powershell.exe。
        if (useShell && OperatingSystem.IsWindows() && args.Count == 0)
            command = WrapPowerShellScript(command, workDir);
        // 日志头用：cmd 走 /c 整行，process 走 exe + args；与真正启动的命令行一致（含脚本封装）。
        var commandLine = args.Count == 0 ? command : command + " " + string.Join(' ', args);
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = options.InputText is not null,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // StandardInputEncoding 只在 stdin 被重定向时才允许设置，否则 Process.Start 直接抛
        // InvalidOperationException（不写 stdin 的命令全部启动失败）。
        if (psi.RedirectStandardInput) psi.StandardInputEncoding = Encoding.UTF8;
        if (env is not null)
        {
            foreach (var kv in env) psi.Environment[kv.Key] = Expand(kv.Value, env);
        }
        if (options.ExtraEnv is not null)
        {
            foreach (var kv in options.ExtraEnv) psi.Environment[kv.Key] = kv.Value;
        }
        if (options.InputText is not null)
        {
            PrepareInput(options, psi);
        }

        if (useShell)
        {
            psi.FileName = shellExecutable
                ?? (OperatingSystem.IsWindows()
                    ? Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe"
                    : "/bin/sh");
            var line = ComposeCommandLine(command, args);
            if (OperatingSystem.IsWindows())
            {
                // cmd 的 /s + 外层引号：整条命令行原样交给 cmd，由它剥掉首尾引号。
                // 不能用 ArgumentList（CreateProcess 会把内层 " 转义成 \"，cmd 就认不出路径）。
                psi.Arguments = "/d /s /c \"" + line + "\"";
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

        // 流式消费 stdout / stderr：按上限保留头尾片段，超限部分丢弃（不再 ReadToEndAsync 全量读入）。
        var outCapture = new BoundedTextBuffer(options.MaxLogBytes);
        var errCapture = new BoundedTextBuffer(options.MaxLogBytes);
        var outTask = PumpAsync(process.StandardOutput, outCapture);
        var errTask = PumpAsync(process.StandardError, errCapture);
        if (options.InputText is not null)
        {
            // 先读 stdout / stderr 再写 stdin：只写不读会让子进程的输出管道塞满。
            try
            {
                await process.StandardInput.WriteAsync(options.InputText).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[tasks] 写入 stdin 失败：{ex.GetType().Name}");
            }
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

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

        // 超时杀进程后也要等读取任务收尾（带短超时），避免管道句柄与任务残留。
        await WaitPumpsAsync(outTask, errTask).ConfigureAwait(false);
        var stdout = outCapture.Render();
        var stderr = errCapture.Render();
        var merged = Merge(stdout, stderr);
        if (stderr.Length > 0 && merged.Length > options.MaxLogBytes && options.MaxLogBytes > 0)
            merged = TruncateHeadTail(merged, options.MaxLogBytes);
        sw.Stop();

        if (timedOut)
        {
            var reason = ct.IsCancellationRequested ? "已取消" : $"任务超时（{timeoutMs / 1000.0:0.#} 秒）";
            _log?.Invoke($"[tasks] {reason}：{command}");
            return AttachLog(new TaskRunResult(false, null, merged, reason, sw.ElapsedMilliseconds));
        }

        var code = process.ExitCode;
        _log?.Invoke($"[tasks] exit={code} ({sw.ElapsedMilliseconds}ms)：{command}");
        return AttachLog(new TaskRunResult(code == 0, code, merged, null, sw.ElapsedMilliseconds));

        // 自动化作业执行时落一份验证日志：飞书卡片脚注与事后排查都指向 last.log。
        // B1-4-6：archive / last.log 走原子写，last.log 更新在进程内串行并持跨进程写锁。
        TaskRunResult AttachLog(TaskRunResult result)
        {
            if (string.IsNullOrWhiteSpace(options.LogLabel)) return result;
            var dir = Path.Combine(_root, ".vscode", ".wci", "validation");
            var last = Path.Combine(dir, "last.log");
            try
            {
                WorkspaceStore.CreateDirectory(dir);
                var label = SanitizeLabel(options.LogLabel);
                var stamp = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH-mm-ss-fff");
                var archive = Path.Combine(dir, label + "-" + stamp + ".log");
                var body = result.Output.Length == 0
                    ? ""
                    : result.Output + (result.Output.EndsWith('\n') ? "" : "\n");
                var text = "[chatacp] validation start " + DateTimeOffset.UtcNow.ToString("O") + "\n" +
                           "[chatacp] cwd: " + workDir + "\n" +
                           "[chatacp] command: " + commandLine + "\n" +
                           body +
                           "\n[chatacp] exitCode=" + (result.ExitCode?.ToString() ?? "null") + "\n" +
                           (result.Error is null ? "" : "[chatacp] error: " + result.Error + "\n") +
                           "[chatacp] durationMs=" + result.DurationMs + "\n";
                WorkspaceStore.WriteAllText(archive, text);
                lock (LastLogGate)
                {
                    using var _ = WorkspaceStore.Acquire(last, TimeSpan.FromSeconds(2));
                    WorkspaceStore.WriteAllText(last, text);
                }
                return result with { LogPath = last };
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[tasks] 写入验证日志失败（{last}）：{ex.GetType().Name} {ex.Message}");
                return result;
            }
        }
    }

    // 进程内串行化 last.log 更新（跨进程由 AtomicFile.Acquire 兜底）。
    private static readonly object LastLogGate = new();

    /// <summary>受控输入目录治理上限（B1-4-6）：每工作区最多文件数 / 总字节数。</summary>
    internal const int InputDirMaxFiles = 20;
    internal const long InputDirMaxBytes = 8 * 1024 * 1024;

    /// <summary>
    /// 脚本输入目录（B1-4-6）：<c>%LOCALAPPDATA%/Coax/validation-input/&lt;工作区哈希&gt;</c>，
    /// 工作区哈希沿用 <see cref="BrowserCdp.WorkspaceKey"/>（SHA-256 前 16 位）。
    /// </summary>
    internal static string ResolveInputDir(string workspaceRoot, string? localAppData = null)
    {
        var baseDir = string.IsNullOrWhiteSpace(localAppData)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localAppData;
        if (string.IsNullOrWhiteSpace(baseDir)) baseDir = Path.GetTempPath();
        return Path.Combine(baseDir, "Coax", "validation-input", BrowserCdp.WorkspaceKey(workspaceRoot));
    }

    /// <summary>
    /// 脚本输入三路投递（对齐 ChatACP <c>taskRunner.ts</c>）：临时文件路径、字节数、小文本内联。
    /// stdin 由调用方在进程启动后写入。输入文件落工作区外的受控目录，写后 best-effort 清理最旧文件。
    /// </summary>
    private void PrepareInput(TaskRunOptions options, ProcessStartInfo psi)
    {
        var text = options.InputText!;
        var bytes = Encoding.UTF8.GetByteCount(text);
        psi.Environment["CHATACP_PRIMARY_OUTPUT_BYTES"] = bytes.ToString();
        try
        {
            var dir = ResolveInputDir(_root);
            Directory.CreateDirectory(dir);
            var label = SanitizeLabel(options.InputLabel);
            var path = Path.Combine(dir, $"primary-input-{label}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.txt");
            AtomicFile.WriteAllText(path, text);
            psi.Environment["CHATACP_PRIMARY_OUTPUT_FILE"] = path;
            if (bytes <= InlineInputMaxBytes) psi.Environment["CHATACP_PRIMARY_OUTPUT"] = text;
            CleanupInputDir(dir);
        }
        catch (Exception ex)
        {
            // 文件写失败仍允许 stdin 送达，与 ChatACP 一致。
            psi.Environment["CHATACP_PRIMARY_OUTPUT_ERROR"] = ex.Message;
        }
    }

    private static void CleanupInputDir(string dir)
    {
        try
        {
            var files = new DirectoryInfo(dir).GetFiles("primary-input-*.txt");
            Array.Sort(files, static (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            var count = files.Length;
            long total = 0;
            foreach (var file in files)
            {
                try { total += file.Length; } catch { /* 文件可能已被并发清理 */ }
            }
            foreach (var file in files)
            {
                if (count <= InputDirMaxFiles && total <= InputDirMaxBytes) break;
                try
                {
                    var length = file.Length;
                    file.Delete();
                    count--;
                    total -= length;
                }
                catch
                {
                    // best-effort：单个文件删不掉不拦执行
                }
            }
        }
        catch
        {
            // best-effort：清理异常不拦执行
        }
    }

    /// <summary>文件名标签：只留 <c>[A-Za-z0-9_.-]</c>，最长 48（对齐 ChatACP sanitizeLabel）。</summary>
    private static string SanitizeLabel(string? label)
    {
        var raw = string.IsNullOrWhiteSpace(label) ? "input" : label;
        var chars = raw.Select(c =>
            c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '-' or '_'
                ? c
                : '_').ToArray();
        var safe = new string(chars).Trim('_');
        if (safe.Length == 0) safe = "input";
        return safe.Length > 48 ? safe[..48] : safe;
    }

    /// <summary>VS Code 变量展开：<c>${workspaceFolder}</c>、<c>${workspaceRoot}</c>、<c>${env:NAME}</c>。</summary>
    private string Expand(string value, IReadOnlyDictionary<string, string>? env)
    {
        if (value.Length == 0 || !value.Contains("${", StringComparison.Ordinal)) return value;
        var expanded = value
            .Replace("${workspaceFolder}", _root, StringComparison.OrdinalIgnoreCase)
            .Replace("${workspaceRoot}", _root, StringComparison.OrdinalIgnoreCase);
        return System.Text.RegularExpressions.Regex.Replace(expanded, @"\$\{env:([^}]+)\}", match =>
        {
            var name = match.Groups[1].Value;
            if (env is not null && env.TryGetValue(name, out var local)) return local;
            return Environment.GetEnvironmentVariable(name) ?? "";
        }, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    /// <summary>日志上限：保留头尾片段（各占一半）并标注丢弃量；<paramref name="maxChars"/> ≤ 0 不截断。</summary>
    private static string TruncateHeadTail(string text, int maxChars)
    {
        if (maxChars <= 0 || text.Length <= maxChars) return text;
        var headLength = Math.Max(1, maxChars / 2);
        var tailLength = Math.Max(0, maxChars - headLength);
        var dropped = text.Length - headLength - tailLength;
        var tail = tailLength > 0 ? text[^tailLength..] : "";
        return text[..headLength] + $"…（已截断中间 {dropped} 字符）\n" + tail;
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

    private const int PumpWaitTimeoutMs = 2000;
    private static int _outstandingPumps;
    internal static int OutstandingPumpsForTest => Volatile.Read(ref _outstandingPumps);

    private static async Task PumpAsync(StreamReader reader, BoundedTextBuffer buffer)
    {
        Interlocked.Increment(ref _outstandingPumps);
        try
        {
            var chunk = new char[8192];
            while (true)
            {
                var read = await reader.ReadAsync(chunk, 0, chunk.Length).ConfigureAwait(false);
                if (read <= 0) break;
                buffer.Append(chunk, 0, read);
            }
        }
        catch (Exception)
        {
            // 超时杀进程后管道关闭：结束排空即可。
        }
        finally
        {
            Interlocked.Decrement(ref _outstandingPumps);
        }
    }

    private static async Task WaitPumpsAsync(params Task[] pumps)
    {
        try
        {
            await Task.WhenAny(Task.WhenAll(pumps), Task.Delay(PumpWaitTimeoutMs)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // pump 内部已吞异常。
        }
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

/// <summary>
/// 有界字符捕获：只保留头部与尾部片段（中间丢弃并计数），用于流式消费子进程输出。
/// 未截断时按原顺序返回全部内容；线程安全（泵线程写入、主流程收尾读取）。
/// </summary>
internal sealed class BoundedTextBuffer
{
    private readonly object _gate = new();
    private readonly bool _bounded;
    private readonly int _headLimit;
    private readonly int _tailLimit;
    private readonly StringBuilder _head = new();
    private readonly char[] _tail;
    private int _tailCount;
    private int _tailStart;
    private long _total;

    public BoundedTextBuffer(int maxChars)
    {
        _bounded = maxChars > 0;
        _headLimit = _bounded ? Math.Max(1, maxChars / 2) : int.MaxValue;
        _tailLimit = _bounded ? Math.Max(0, maxChars - _headLimit) : 0;
        _tail = _tailLimit > 0 ? new char[_tailLimit] : [];
    }

    public long TotalChars => Volatile.Read(ref _total);

    public void Append(char[] buffer, int offset, int count)
    {
        if (count <= 0) return;
        lock (_gate)
        {
            _total += count;
            if (!_bounded)
            {
                _head.Append(buffer, offset, count);
                return;
            }
            var headRoom = _headLimit - _head.Length;
            if (headRoom > 0)
            {
                var take = Math.Min(headRoom, count);
                _head.Append(buffer, offset, take);
                offset += take;
                count -= take;
            }
            if (count > 0 && _tailLimit > 0) AppendTailLocked(buffer, offset, count);
        }
    }

    private void AppendTailLocked(char[] buffer, int offset, int count)
    {
        if (count >= _tailLimit)
        {
            Array.Copy(buffer, offset + count - _tailLimit, _tail, 0, _tailLimit);
            _tailStart = 0;
            _tailCount = _tailLimit;
            return;
        }
        for (var i = 0; i < count; i++)
        {
            var pos = (_tailStart + _tailCount) % _tailLimit;
            if (_tailCount < _tailLimit) _tailCount++;
            else _tailStart = (_tailStart + 1) % _tailLimit;
            _tail[pos] = buffer[offset + i];
        }
    }

    public string Render()
    {
        lock (_gate)
        {
            if (!_bounded) return _head.ToString();
            var result = new StringBuilder(_head.Length + _tailCount + 32);
            result.Append(_head);
            var dropped = _total - _head.Length - _tailCount;
            if (dropped > 0) result.Append("…（已截断中间 ").Append(dropped).Append(" 字符）\n");
            AppendTail(result);
            return result.ToString();
        }
    }

    private void AppendTail(StringBuilder sb)
    {
        if (_tailCount == 0) return;
        if (_tailCount == _tailLimit)
        {
            sb.Append(_tail, _tailStart, _tailLimit - _tailStart);
            if (_tailStart > 0) sb.Append(_tail, 0, _tailStart);
        }
        else
        {
            sb.Append(_tail, 0, _tailCount);
        }
    }
}
