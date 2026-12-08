using Coax.Acp;

namespace Coax.Spike;

/// <summary>
/// §5 恢复成功率实测（零额度）：用 Coax.MockAgent 连续演练
/// 「新建会话 → 一轮对话 → 停止 → 新连接 session/load」。
/// 每次记录是否回退 session/new、会话 id 是否保持、是否收到历史回放更新，最后打印成功率。
/// </summary>
public static class RecoveryScenario
{
    public static async Task RunAsync(string cwd, List<string> failures, int attempts = 10)
    {
        var exe = ResolveMockAgent();
        if (exe is null)
        {
            failures.Add("recovery: 找不到 Coax.MockAgent.exe（先构建 desktop\\Coax.slnx）");
            return;
        }

        var ok = 0;
        for (var i = 1; i <= attempts; i++)
        {
            var sessionId = "";
            try
            {
                await using (var first = NewSession(exe, cwd))
                {
                    await first.StartAsync();
                    var created = await first.NewSessionAsync();
                    sessionId = created.SessionId;
                    var prompt = await first.PromptAsync($"recovery probe {i}");
                    if (prompt.StopReason != "end_turn")
                        throw new InvalidOperationException($"stop={prompt.StopReason}");
                    await first.StopAsync();
                }

                var updates = 0;
                await using var second = NewSession(exe, cwd);
                second.Update += _ => Interlocked.Increment(ref updates);
                await second.StartAsync();
                var loaded = await second.LoadSessionAsync(sessionId);
                await Task.Delay(300);
                var noFallback = !second.LastLoadFellBack && string.IsNullOrEmpty(second.LastLoadError);
                var sameId = string.Equals(loaded.SessionId, sessionId, StringComparison.Ordinal);
                var good = noFallback && sameId && updates > 0;
                if (good) ok++;
                Console.WriteLine($"  [R5-RECOVERY] attempt={i} ok={good} fallback={second.LastLoadFellBack} " +
                                  $"error='{second.LastLoadError}' sameId={sameId} updates={updates}");
                await second.StopAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  [R5-RECOVERY] attempt={i} ok=False error={ex.GetType().Name}: {ex.Message}");
            }
        }

        var rate = attempts == 0 ? 0 : (double)ok / attempts;
        Console.WriteLine($"  [R5-RECOVERY-RATE] {ok}/{attempts} = {rate:P0}");
        Check(failures, "R5-RECOVERY-RATE", ok == attempts, $"{ok}/{attempts}");
    }

    /// <summary>
    /// 获准模型（设计文档 §5 要求显式固定）：本机 MyFlicker 桥上的 DeepSeek-V4.1-Flash，
    /// 走 <c>127.0.0.1:17889</c> 本地桥，按次计费；每次采样 6 轮、每轮一句短回复。
    /// </summary>
    public const string ApprovedModel = "myflickerbridge-claude-myflicker-deepseek-v4-1-flash";

    /// <summary>
    /// §5 真实模型恢复实测：用本机 grok CLI 固定到获准模型，跑
    /// 「N 轮对话 → 停止 → 新连接 session/load」，检查会话 id 保持、无回退、历史回放非空，
    /// 同时记录每轮耗时、更新条数与 token 用量，作为真实长会话恢复与成本约束的采样。
    /// </summary>
    public static async Task RunRealAsync(string cwd, List<string> failures, int turns = 6, int attempts = 2,
        string? model = null)
    {
        var exe = GrokLocation.ResolveExecutable();
        var pinned = string.IsNullOrWhiteSpace(model) ? ApprovedModel : model!;
        var workDir = Path.Combine(cwd, "recovery-real");
        Directory.CreateDirectory(workDir);

        var ok = 0;
        var modelPinned = true;
        var totalTokens = 0L;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            var sessionId = "";
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var turnUpdates = new List<int>();
            var reportedModel = "";
            try
            {
                await using (var first = RealSession(exe, workDir, pinned))
                {
                    await first.StartAsync();
                    var created = await first.NewSessionAsync();
                    sessionId = created.SessionId;
                    reportedModel = first.CurrentModelId ?? "";
                    if (!string.Equals(reportedModel, pinned, StringComparison.Ordinal)) modelPinned = false;
                    for (var turn = 1; turn <= turns; turn++)
                    {
                        var seen = 0;
                        Action<GrokUpdate> count = _ => Interlocked.Increment(ref seen);
                        first.Update += count;
                        var prompt = await first.PromptAsync($"Reply with exactly: RECOVERY-REAL-{turn}");
                        first.Update -= count;
                        if (prompt.StopReason != "end_turn")
                            throw new InvalidOperationException($"turn {turn} stop={prompt.StopReason}");
                        totalTokens += prompt.Usage?.TotalTokens ?? 0;
                        turnUpdates.Add(seen);
                    }
                    await first.StopAsync();
                }

                var updates = 0;
                await using var second = RealSession(exe, workDir, pinned);
                second.Update += _ => Interlocked.Increment(ref updates);
                await second.StartAsync();
                var loaded = await second.LoadSessionAsync(sessionId);
                await Task.Delay(800);
                var noFallback = !second.LastLoadFellBack && string.IsNullOrEmpty(second.LastLoadError);
                var sameId = string.Equals(loaded.SessionId, sessionId, StringComparison.Ordinal);
                var good = noFallback && sameId && updates > 0;
                if (good) ok++;
                Console.WriteLine($"  [R5-REAL-RECOVERY] attempt={attempt} turns={turns} ok={good} " +
                                  $"model={pinned} reported='{reportedModel}' tokens={totalTokens} " +
                                  $"fallback={second.LastLoadFellBack} error='{second.LastLoadError}' " +
                                  $"sameId={sameId} updates={updates} turnUpdates=[{string.Join(",", turnUpdates)}] " +
                                  $"elapsedMs={sw.ElapsedMilliseconds}");
                await second.StopAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  [R5-REAL-RECOVERY] attempt={attempt} ok=False model={pinned} " +
                                  $"elapsedMs={sw.ElapsedMilliseconds} error={ex.GetType().Name}: {ex.Message}");
            }
        }

        var rate = attempts == 0 ? 0 : (double)ok / attempts;
        Console.WriteLine($"  [R5-REAL-RECOVERY-RATE] {ok}/{attempts} = {rate:P0} turns={turns} " +
                          $"model={pinned} tokens={totalTokens}");
        Check(failures, "R5-REAL-RECOVERY-RATE", ok == attempts, $"{ok}/{attempts} turns={turns}");
        Check(failures, "R5-REAL-MODEL-PINNED", modelPinned, $"model={pinned}");
    }

    private static GrokSession RealSession(string exe, string cwd, string model) => new(new GrokSessionOptions
    {
        Cwd = cwd,
        ExecutablePath = exe,
        Model = model,
        AlwaysApprove = true,
        FsBridgeEnabled = false,
        TerminalBridgeEnabled = false,
        InitializeTimeoutMs = 120_000,
        NewSessionTimeoutMs = 120_000,
        StopGraceMs = 3000,
        // 本场景验证的是宿主 / stdio 崩溃恢复路径，必须走独立进程，不能接 leader。
        LeaderEnabled = false,
    });

    private static GrokSession NewSession(string exe, string cwd) => new(new GrokSessionOptions
    {
        Cwd = cwd,
        CommandOverride = exe,
        ArgsOverride = [],
        AlwaysApprove = false,
        FsBridgeEnabled = false,
        TerminalBridgeEnabled = false,
        StopGraceMs = 3000,
        LeaderEnabled = false,
    });

    private static string? ResolveMockAgent()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "desktop"))) dir = dir.Parent;
        if (dir is null) return null;
        // TFM 目录名从当前产物推出（升级 .NET 后不用改这里）；旧 net9.0 产物也认。
        var tfm = Path.GetFileName(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        foreach (var config in new[] { "Debug", "Release" })
        foreach (var folder in new[] { tfm, "net10.0", "net9.0" })
        {
            var path = Path.Combine(dir.FullName, "desktop", "Coax.MockAgent", "bin", config, folder, "Coax.MockAgent.exe");
            if (File.Exists(path)) return path;
        }
        return null;
    }

    private static void Check(List<string> failures, string name, bool ok, string detail)
    {
        Console.WriteLine($"  [{name}] {(ok ? "PASS" : "FAIL")} {detail}");
        if (!ok) failures.Add(name + ": " + detail);
    }
}
