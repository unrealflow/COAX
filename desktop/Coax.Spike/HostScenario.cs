using System.Diagnostics;
using Coax.Acp;

namespace Coax.Spike;

/// <summary>
/// §4-7 ACP 宿主进程边界与崩溃恢复：
/// agent 由 Coax.AcpHost 持有 → 杀掉宿主 → 界面侧按退避重启宿主并 session/load → 新回合可用。
/// </summary>
internal static class HostScenario
{
    public static async Task RunAsync(string cwd, List<string> failures)
    {
        Console.WriteLine("=== 场景 host：宿主进程边界 / 崩溃恢复 ===");

        Check(failures, "HOST-AVAILABLE", AcpHostTransport.Available, "Coax.AcpHost.exe 可解析");
        if (!AcpHostTransport.Available) return;

        var mock = ResolveMockAgent();
        Check(failures, "HOST-MOCK", mock is not null, mock ?? "(missing)");
        if (mock is null) return;

        var reconnecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var updates = new List<string>();

        await using var session = new GrokSession(new GrokSessionOptions
        {
            Cwd = cwd,
            CommandOverride = mock,
            ArgsOverride = [],
            HostTransport = true,
            LeaderEnabled = false,
            FsBridgeEnabled = false,
            TerminalBridgeEnabled = false,
            Log = msg => Console.WriteLine("  [session] " + msg),
        });
        session.Update += u =>
        {
            if (u.Kind == GrokUpdateKind.AgentMessageChunk && u.Text is not null) updates.Add(u.Text);
        };
        session.HostReconnecting += () => reconnecting.TrySetResult();
        session.HostReconnected += () => reconnected.TrySetResult();
        session.ProcessExited += code => exited.TrySetResult(code);

        try
        {
            await session.StartAsync();
            await session.NewSessionAsync();

            var hostPid = AcpHostTransport.HostPid;
            var agentPid = session.ProcessId;
            var sessionId = session.SessionId;
            Check(failures, "HOST-ATTACHED",
                hostPid is not null && agentPid is not null && hostPid != agentPid,
                $"host={hostPid} agent={agentPid} session={sessionId}");

            var before = await session.PromptAsync("[mock-stop:end_turn]");
            Check(failures, "HOST-PROMPT-BEFORE",
                before.StopReason == "end_turn",
                $"stopReason={before.StopReason}");

            // 模拟宿主崩溃：宿主与它持有的 agent 一起消失，界面进程仍在。
            using (var host = Process.GetProcessById(hostPid!.Value))
            {
                host.Kill(entireProcessTree: true);
                host.WaitForExit(5_000);
            }

            var back = await WaitAsync(reconnecting.Task, 15_000);
            Check(failures, "HOST-RECONNECTING", back, $"fired={back}");

            var recovered = await WaitAsync(reconnected.Task, 75_000);
            Check(failures, "HOST-RECOVERED", recovered, $"fired={recovered}");

            var newHostPid = AcpHostTransport.HostPid;
            var newAgentPid = session.ProcessId;
            Check(failures, "HOST-NEW-PIDS",
                newHostPid is not null && newAgentPid is not null && newHostPid != newAgentPid &&
                newHostPid != hostPid && newAgentPid != agentPid,
                $"host={hostPid}->{newHostPid} agent={agentPid}->{newAgentPid}");
            Check(failures, "HOST-SESSION-KEPT", session.SessionId == sessionId,
                $"session={session.SessionId} expected={sessionId}");
            Check(failures, "HOST-NO-EXIT-EVENT", !exited.Task.IsCompleted,
                $"fired={exited.Task.IsCompleted}");

            if (recovered)
            {
                var after = await session.PromptAsync("[mock-stop:end_turn]");
                Check(failures, "HOST-PROMPT-AFTER",
                    after.StopReason == "end_turn",
                    $"stopReason={after.StopReason} replayed={updates.Count}");
            }

            await session.StopAsync();
        }
        catch (Exception ex)
        {
            failures.Add("HOST-EXCEPTION " + ex);
            Console.WriteLine("  FAIL HOST-EXCEPTION " + ex.Message);
        }
        finally
        {
            AcpHostTransport.Shutdown();
        }

        Console.WriteLine();
    }

    private static async Task<bool> WaitAsync(Task task, int timeoutMs)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>仓库构建输出里的 Coax.MockAgent（与桌面端 ResolveMockAgent 同口径）。
    /// 同目录的随包副本优先：AOT Spike 旁路目录里放的是 AOT mock。</summary>
    private static string? ResolveMockAgent()
    {
        var dir = AppContext.BaseDirectory;
        var local = Path.Combine(dir, "Coax.MockAgent.exe");
        if (File.Exists(local)) return local;
        for (var i = 0; i < 12 && dir is not null; i++)
        {
            foreach (var config in new[] { "Release", "Debug" })
            {
                var candidate = Path.Combine(dir, "Coax.MockAgent", "bin", config, "net10.0",
                    "Coax.MockAgent.exe");
                if (File.Exists(candidate)) return candidate;
                candidate = Path.Combine(dir, "desktop", "Coax.MockAgent", "bin", config, "net10.0",
                    "Coax.MockAgent.exe");
                if (File.Exists(candidate)) return candidate;
            }
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
        }
        return null;
    }

    private static void Check(List<string> failures, string name, bool ok, string detail)
    {
        Console.WriteLine($"{name}  {(ok ? "ok" : "FAIL")}  {detail}");
        if (!ok) failures.Add($"{name} {detail}");
    }
}
