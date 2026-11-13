using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Coax.Desktop.Services;

/// <summary>一条 cron 作业（对齐 cronConfig.ts 的形状；持久化到 <c>~/.chatacp/cron.json</c>）。</summary>
public sealed record CronJob(string Id, string Cron, string Prompt, bool Enabled, DateTimeOffset? NextRun, DateTimeOffset? LastRun);

/// <summary>auto-continue 判定结果；<see cref="Continue"/> 为 true 时 <see cref="Prompt"/> 是要重发的提示。</summary>
public sealed record AutoContinueDecision(bool Continue, string? Prompt, string Reason);

/// <summary>工作区 git 快照；git 缺失或非仓库时 <see cref="Available"/> 为 false 并带 <see cref="Error"/>。</summary>
public sealed record GitSnapshot(bool Available, string? Head, string? Branch, int ChangedFiles, string? DiffStat, string? Porcelain, string? Error);

/// <summary>
/// 自动化聚合（plan §4.9）：cron 调度 + 任务执行 + auto-continue 判定 + git 快照 + 飞书推送 + 上下文构建。
///
/// 配置只读共用来源（§11-8）：auto-continue 读 <c>~/.chatacp/auto-continue.json</c>、
/// webhook 读 <c>agents.json</c>；cron 作业写桌面版自己的 <c>~/.chatacp/cron.json</c>。
/// </summary>
public sealed class AutomationService : IAsyncDisposable
{
    private static readonly HttpClient Http = new() { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    private const int SchedulerIntervalMs = 20_000;
    private const int GitTimeoutMs = 20_000;

    private readonly string _cwd;
    private readonly Action<string>? _log;
    private readonly TaskRunner _tasks;
    private readonly string _cronPath;
    private readonly object _gate = new();
    private readonly List<CronJob> _jobs = [];
    private Timer? _timer;

    public AutomationService(string cwd, Action<string>? log = null)
    {
        _cwd = cwd;
        _log = log;
        _tasks = new TaskRunner(cwd, log);
        _cronPath = Path.Combine(SharedConfig.Home, "cron.json");
        LoadJobs();
    }

    public IReadOnlyList<CronJob> Jobs
    {
        get { lock (_gate) return _jobs.ToList(); }
    }

    /// <summary>任务执行器（<c>.vscode/tasks.json</c> 的 shell/process 任务；面板直接驱动）。</summary>
    public TaskRunner Tasks => _tasks;

    /// <summary>Validation 配置（读写 <c>agents.json</c> 的 <c>validation</c> 段）。</summary>
    public ValidationSettings LoadValidation() => ValidationSettings.Load();

    public void SaveValidation(ValidationSettings settings) => settings.Save();

    /// <summary>按当前配置跑一次 Validation（source=task → tasks.json；source=script → 直接命令）。</summary>
    public Task<ValidationResult> RunValidationAsync(ValidationSettings settings) =>
        settings.RunAsync(_cwd, _log);

    public event Action? Changed;

    /// <summary>到点事件：谁订阅谁负责真正跑，服务本身只负责计时与重算 NextRun。</summary>
    public event Action<CronJob>? JobFired;

    // ─────────────────────────── cron（cronScheduler.ts + cronConfig.ts） ───────────────────────────

    public CronJob AddJob(string id, string cron, string prompt, bool enabled = true)
    {
        CronJob job;
        lock (_gate)
        {
            var index = _jobs.FindIndex(j => j.Id == id);
            var last = index >= 0 ? _jobs[index].LastRun : null;
            job = new CronJob(id, cron, prompt, enabled, enabled ? NextOrNull(cron) : null, last);
            if (index >= 0) _jobs[index] = job;
            else _jobs.Add(job);
        }
        Persist();
        Changed?.Invoke();
        return job;
    }

    public bool RemoveJob(string id)
    {
        bool removed;
        lock (_gate) removed = _jobs.RemoveAll(j => j.Id == id) > 0;
        if (!removed) return false;
        Persist();
        Changed?.Invoke();
        return true;
    }

    public void SetJobEnabled(string id, bool enabled)
    {
        lock (_gate)
        {
            var index = _jobs.FindIndex(j => j.Id == id);
            if (index < 0) return;
            var job = _jobs[index];
            _jobs[index] = job with { Enabled = enabled, NextRun = enabled ? NextOrNull(job.Cron) : null };
        }
        Persist();
        Changed?.Invoke();
    }

    /// <summary>每 20s 检查一次（Timer）；到点触发 <see cref="JobFired"/> 并重算 NextRun。</summary>
    public void StartScheduler()
    {
        lock (_gate)
        {
            _timer ??= new Timer(_ => Tick(), null, SchedulerIntervalMs, SchedulerIntervalMs);
        }
    }

    public void StopScheduler()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    private void Tick()
    {
        List<CronJob> fired;
        try
        {
            var now = DateTimeOffset.Now;
            fired = [];
            lock (_gate)
            {
                for (var i = 0; i < _jobs.Count; i++)
                {
                    var job = _jobs[i];
                    if (!job.Enabled || job.NextRun is null || now < job.NextRun.Value) continue;
                    var updated = job with { LastRun = now, NextRun = NextOrNull(job.Cron) };
                    _jobs[i] = updated;
                    fired.Add(updated);
                }
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[automation] cron 检查异常：{ex.GetType().Name}");
            return;
        }

        if (fired.Count == 0) return;
        Persist();
        // 事件在锁外触发，避免订阅方回调里再进锁造成死锁。
        Changed?.Invoke();
        foreach (var job in fired)
        {
            try { JobFired?.Invoke(job); }
            catch (Exception ex) { _log?.Invoke($"[automation] JobFired 处理异常：{ex.GetType().Name}"); }
        }
    }

    private DateTimeOffset? NextOrNull(string cron)
    {
        if (!CronExpression.TryParse(cron, out var expr, out var error) || expr is null)
        {
            _log?.Invoke($"[automation] cron 表达式无效（{cron}）：{error}");
            return null;
        }
        var next = expr.Next(DateTimeOffset.Now);
        return next == DateTimeOffset.MaxValue ? null : next;
    }

    private void LoadJobs()
    {
        try
        {
            if (!File.Exists(_cronPath)) return;
            if (JsonNode.Parse(File.ReadAllText(_cronPath)) is not JsonObject root) return;
            if (root["jobs"] is not JsonArray array) return;

            foreach (var item in array)
            {
                if (item is not JsonObject o) continue;
                var id = Str(o, "id");
                var cron = Str(o, "cron");
                if (id is null || cron is null) continue;
                var enabled = o["enabled"] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : true;
                _jobs.Add(new CronJob(
                    id,
                    cron,
                    Str(o, "prompt") ?? "继续",
                    enabled,
                    enabled ? NextOrNull(cron) : null,
                    ParseTime(o["lastRun"])));
            }
        }
        catch (Exception ex)
        {
            // 损坏的 cron.json 不应影响启动：当作空作业表，后续写入会覆盖。
            _log?.Invoke($"[automation] cron.json 损坏，已忽略：{ex.GetType().Name}");
        }
    }

    private void Persist()
    {
        try
        {
            List<CronJob> snapshot;
            lock (_gate) snapshot = _jobs.ToList();

            var array = new JsonArray();
            foreach (var job in snapshot)
            {
                array.Add(new JsonObject
                {
                    ["id"] = job.Id,
                    ["cron"] = job.Cron,
                    ["prompt"] = job.Prompt,
                    ["enabled"] = job.Enabled,
                    ["lastRun"] = job.LastRun?.ToString("o"),
                });
            }

            Directory.CreateDirectory(SharedConfig.Home);
            var payload = new JsonObject { ["version"] = 1, ["jobs"] = array };
            File.WriteAllText(_cronPath, payload.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[automation] cron 持久化失败：{ex.GetType().Name}");
        }
    }

    // ─────────────────────────── auto-continue（autoContinue.ts） ───────────────────────────

    /// <summary>
    /// 读 <c>~/.chatacp/auto-continue.json</c> 判定是否续跑（fail-closed：缺 enabled / 超上限 / 未命中都不续跑）。
    /// pattern 采用「包含 + glob」语义，因为配置里放的是错误信息片段。
    /// </summary>
    public AutoContinueDecision EvaluateAutoContinue(string assistantText, string? stopReason, int consecutiveSoFar)
    {
        try
        {
            var cfg = SharedConfig.AutoContinue;
            if (cfg.GetBool("enabled") != true)
                return new AutoContinueDecision(false, null, "auto-continue 未启用（enabled != true）");

            var max = cfg.GetInt("maxConsecutive") ?? 3;
            if (consecutiveSoFar >= max)
                return new AutoContinueDecision(false, null, $"已连续续跑 {consecutiveSoFar} 次，达到上限 {max}");

            var prompt = cfg.GetString("prompt");
            if (string.IsNullOrWhiteSpace(prompt)) prompt = "继续";

            var text = assistantText ?? "";
            foreach (var pattern in cfg.GetStrings("patterns"))
            {
                if (pattern.Length > 0 && Glob(pattern, text))
                    return new AutoContinueDecision(true, prompt, $"命中续跑模式：{pattern}");
            }

            if (IsResumableStop(stopReason))
                return new AutoContinueDecision(true, prompt, $"可续跑的结束原因：{stopReason}");

            return new AutoContinueDecision(false, null, "未命中任何续跑模式");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[automation] auto-continue 判定异常：{ex.GetType().Name}");
            return new AutoContinueDecision(false, null, "判定异常，已跳过续跑");
        }
    }

    private static bool IsResumableStop(string? stopReason)
    {
        if (string.IsNullOrWhiteSpace(stopReason)) return false;
        return stopReason.Trim().ToLowerInvariant() switch
        {
            "max_tokens" or "max_output_tokens" or "length" or "token_limit" => true,
            _ => false,
        };
    }

    /// <summary>简单 glob：<c>*</c> 任意、<c>?</c> 单字，大小写不敏感；不锚定（含匹配语义）。</summary>
    private static bool Glob(string pattern, string text)
    {
        if (pattern == "*") return true;
        var regex = Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".");
        return Regex.IsMatch(text, regex, RegexOptions.IgnoreCase | RegexOptions.Singleline);
    }

    // ─────────────────────────── git 快照（gitSnapshot.ts） ───────────────────────────

    public async Task<GitSnapshot> CaptureGitSnapshotAsync(CancellationToken ct = default)
    {
        try
        {
            var head = await GitAsync(["rev-parse", "HEAD"], ct).ConfigureAwait(false);
            if (!head.Ok)
                return new GitSnapshot(false, null, null, 0, null, null, head.Error ?? "不是 git 仓库或 git 不可用");

            var branch = await GitAsync(["symbolic-ref", "--short", "HEAD"], ct).ConfigureAwait(false);
            var status = await GitAsync(["status", "--porcelain"], ct).ConfigureAwait(false);
            var diff = await GitAsync(["diff", "--stat"], ct).ConfigureAwait(false);

            var porcelain = status.Ok ? status.Output.TrimEnd('\r', '\n') : null;
            var changed = string.IsNullOrEmpty(porcelain)
                ? 0
                : porcelain.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;

            return new GitSnapshot(
                true,
                head.Output.Trim(),
                branch.Ok ? branch.Output.Trim() : null,
                changed,
                diff.Ok ? diff.Output.TrimEnd('\r', '\n') : null,
                porcelain,
                null);
        }
        catch (Exception ex)
        {
            return new GitSnapshot(false, null, null, 0, null, null, "git 快照失败：" + ex.GetType().Name);
        }
    }

    private async Task<(bool Ok, string Output, string? Error)> GitAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = _cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(_cwd);
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            // Win32Exception（git 不在 PATH）等都在这里收口，不向上抛。
            return (false, "", "git 启动失败：" + ex.GetType().Name);
        }

        var outTask = process.StandardOutput.ReadToEndAsync();
        var errTask = process.StandardError.ReadToEndAsync();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(GitTimeoutMs);
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch (Exception) { /* 已退出 */ }
            return (false, "", "git 命令超时");
        }

        var stdout = await SafeAsync(outTask).ConfigureAwait(false);
        var stderr = await SafeAsync(errTask).ConfigureAwait(false);
        if (process.ExitCode == 0) return (true, stdout, null);
        var error = stderr.Trim();
        return (false, stdout, error.Length > 0 ? error : $"git 退出码 {process.ExitCode}");
    }

    // ─────────────────────────── 诊断 / 文件建议 / 上下文 ───────────────────────────

    /// <summary>诊断汇聚：§11-2 不挂 LSP，保留调用点并返回空集 + 标注。</summary>
    public JsonObject CollectDiagnostics() => new()
    {
        ["items"] = new JsonArray(),
        ["note"] = "不挂 LSP（§11-2 决策）：返回空诊断集",
    };

    /// <summary>文件建议（fileSuggest.ts）：按查询词给工作区文件路径打分，返回相对路径。</summary>
    public IReadOnlyList<string> SuggestFiles(string query, int limit = 12)
    {
        if (limit <= 0) limit = 12;
        var terms = Split(query);
        var scored = new List<(string Rel, int Score)>();
        var seen = 0;

        foreach (var file in Walk(_cwd))
        {
            var rel = Path.GetRelativePath(_cwd, file).Replace('\\', '/');
            var name = Path.GetFileName(rel);
            var score = 0;
            foreach (var term in terms)
            {
                if (name.Contains(term, StringComparison.OrdinalIgnoreCase)) score += 8;
                else if (rel.Contains(term, StringComparison.OrdinalIgnoreCase)) score += 4;
            }
            if (score > 0 || terms.Length == 0) scored.Add((rel, Math.Max(score, 1)));
            if (++seen >= 20_000) break;
        }

        return scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Rel, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .Select(x => x.Rel)
            .ToList();
    }

    /// <summary>
    /// 上下文构建（contextBuilder.ts）。「已打开编辑器」改为由宿主补充：
    /// 这里返回工作区文件建议 + 诊断占位 + git 快照；git 调用是同步阻塞（短命令，可接受）。
    /// </summary>
    public JsonObject BuildContext(string? query = null, int maxFiles = 8)
    {
        var files = new JsonArray();
        foreach (var path in SuggestFiles(query ?? "", maxFiles)) files.Add(path);

        JsonObject git;
        if (Directory.Exists(Path.Combine(_cwd, ".git")))
        {
            var snapshot = CaptureGitSnapshotAsync().GetAwaiter().GetResult();
            git = new JsonObject
            {
                ["available"] = snapshot.Available,
                ["head"] = snapshot.Head,
                ["branch"] = snapshot.Branch,
                ["changedFiles"] = snapshot.ChangedFiles,
                ["diffStat"] = snapshot.DiffStat,
            };
        }
        else
        {
            git = new JsonObject { ["available"] = false, ["error"] = "工作区不是 git 仓库" };
        }

        return new JsonObject
        {
            ["cwd"] = _cwd,
            ["query"] = query,
            ["files"] = files,
            ["diagnostics"] = CollectDiagnostics(),
            ["git"] = git,
            ["openedFiles"] = new JsonArray(),
            ["note"] = "已打开文件由宿主（应用内会话/编辑器）补充；诊断见 §11-2。",
        };
    }

    // ─────────────────────────── 飞书推送（feishuPush.ts） ───────────────────────────

    /// <summary>
    /// POST 外部 webhook（<c>agents.json</c> 的 <c>automation.feishuWebhook</c> 或 <c>feishu.webhook</c>）。
    /// 超时 8s；任何失败返回 false，绝不抛；日志不出现 webhook 明文。
    /// </summary>
    public async Task<bool> PushFeishuAsync(string title, string body, CancellationToken ct = default)
    {
        try
        {
            var agents = SharedConfig.Agents;
            var webhook = agents.GetString("automation", "feishuWebhook") ?? agents.GetString("feishu", "webhook");
            if (string.IsNullOrWhiteSpace(webhook))
            {
                _log?.Invoke("[automation] 未配置飞书 webhook（agents.json automation.feishuWebhook / feishu.webhook）");
                return false;
            }

            var payload = new JsonObject
            {
                ["msg_type"] = "text",
                ["content"] = new JsonObject { ["text"] = title + "\n" + body },
            };

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await Http.PostAsync(webhook, content, cts.Token).ConfigureAwait(false);
            _log?.Invoke($"[automation] 飞书推送 {(response.IsSuccessStatusCode ? "成功" : "失败")} status={(int)response.StatusCode}");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            // 脱敏：异常文本可能带 webhook URL / token，只记类型名。
            _log?.Invoke($"[automation] 飞书推送异常：{ex.GetType().Name}");
            return false;
        }
    }

    // ─────────────────────────── 小工具 ───────────────────────────

    public ValueTask DisposeAsync()
    {
        StopScheduler();
        return ValueTask.CompletedTask;
    }

    private static readonly string[] SkipDirs =
        [".git", "bin", "obj", "node_modules", ".vs", "dist", "artifacts", ".playwright-cli", ".tmp"];

    private static IEnumerable<string> Walk(string root, int depth = 0)
    {
        if (depth > 12 || !Directory.Exists(root)) yield break;
        IEnumerable<string> files;
        IEnumerable<string> dirs;
        try
        {
            files = Directory.EnumerateFiles(root);
            dirs = Directory.EnumerateDirectories(root);
        }
        catch (Exception) { yield break; }

        foreach (var file in files) yield return file;
        foreach (var dir in dirs)
        {
            if (SkipDirs.Contains(Path.GetFileName(dir), StringComparer.OrdinalIgnoreCase)) continue;
            foreach (var file in Walk(dir, depth + 1)) yield return file;
        }
    }

    private static string[] Split(string? query) =>
        string.IsNullOrWhiteSpace(query)
            ? []
            : query.Split([' ', '\t', '，', ',', '/', '\\', ':', '.'], StringSplitOptions.RemoveEmptyEntries);

    private static async Task<string> SafeAsync(Task<string> task)
    {
        try { return await task.ConfigureAwait(false); }
        catch (Exception) { return ""; }
    }

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static DateTimeOffset? ParseTime(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var s) && DateTimeOffset.TryParse(s, out var parsed)) return parsed;
            if (value.TryGetValue<long>(out var ms))
            {
                try { return DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime(); }
                catch (ArgumentOutOfRangeException) { return null; }
            }
        }
        return null;
    }
}
