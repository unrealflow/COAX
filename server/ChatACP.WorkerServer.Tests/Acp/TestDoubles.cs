using System.Diagnostics;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Acp;

// ───────────────────────────── test doubles ─────────────────────────────

internal sealed class StubEventSink : IWorkerEventSink
{
    public readonly List<string> Logs = [];
    public readonly List<(string WorkerId, string Status)> StatusEvents = [];

    public void Log(string level, string message)
    {
        lock (Logs) Logs.Add($"[{level}] {message}");
    }

    public void WorkerStatus(string workspaceId, string workerId, string? localId, string status, bool? busy)
    {
        lock (StatusEvents) StatusEvents.Add((workerId, status));
    }

    // 其余事件本层不消费。
    public void WorkspaceChanged(IReadOnlyList<WorkspaceInfo> workspaces) { }
    public void WorkerChanged(string workspaceId, WorkerListItem worker) { }
    public void WorkerRemoved(string workspaceId, string workerId) { }
    public void WorkerFocus(string workspaceId, string workerId) { }
    public void WorkerChunk(string workspaceId, string workerId, string localId, WorkerMessageRecord record, long revision) { }
    public void WorkerMessages(string workspaceId, string workerId, string localId, List<WorkerMessageRecord> messages, bool truncated, long revision) { }
    public void WorkerMetrics(string workspaceId, string workerId, int pid, double cpuPercent, long memBytes, double uptimeSec) { }
    public void PermissionRequested(string workspaceId, PendingPermissionInfo info) { }
    public void PermissionResolved(string workspaceId, string requestId) { }
    public void ConfirmRequested(string workspaceId, PendingConfirmInfo info) { }
    public void ConfirmResolved(string workspaceId, string requestId) { }
    public void ElicitationRequested(string workspaceId, PendingElicitationInfo info) { }
    public void ElicitationResolved(string workspaceId, string requestId) { }
    public void PlanRequested(string workspaceId, PendingPlanInfo info) { }
    public void PlanResolved(string workspaceId, string requestId) { }
    public void WorkflowChanged(string workspaceId, IReadOnlyList<WorkflowListItem> workflows) { }
    public void WorkflowScript(string workflowId, string script, WorkflowDiagnostics? diagnostics, string? metaName, string? metaDescription, string? filePath, string? storage) { }
    public void WorkflowState(string workspaceId, string workflowId, WorkflowRun run, string? lastError, string? reportPath) { }
    public void WorkflowFocus(string workspaceId, string workflowId) { }
    public void WorkflowDiagnostics(string workspaceId, string workflowId, WorkflowDiagnostics diag) { }
    public void WorkflowExported(string workspaceId, string workflowId, string path) { }
    public void SpectatorsChanged(IReadOnlyList<SubagentSpectatorUi> spectators) { }
    public void AgentsChanged(string? workspaceId, IReadOnlyList<AgentNameEntry> names) { }
}

internal sealed class StubAgentsConfig : IAgentsConfig
{
    public Dictionary<string, AgentEntry> Agents { get; } = new(StringComparer.OrdinalIgnoreCase);
    public WorkersConfigView Workers { get; set; } = new();
    public JsonObject? Theme { get; set; }

    public AgentEntry? GetAgent(string name) => Agents.TryGetValue(name, out var e) ? e : null;
    public List<AgentNameEntry> GetAgentNames() => Agents.Keys.Select(n => new AgentNameEntry { Name = n }).ToList();
    public void PatchLastUsed(string duty, string agentName, string? label, string? modelId) { }
    public void RemoveLastUsed(string duty) { }
    public void PatchWorkflowLast(JsonObject patch) { }
    public JsonObject? GetWorkflowLast() => null;
    public JsonObject? GetTheme() => Theme;
    public event Action? OnChanged { add { } remove { } }
}

/// <summary>AgentReverseHandlers 默认实现（真实写盘 / 读盘，权限/ elicitation 可记录可注入）。</summary>
internal sealed class StubHandlers
{
    public List<(string ToolName, List<string> OptionIds)> PermissionCalls = [];
    public Func<string, List<PermissionOptionInfo>, string?>? PermissionResponder { get; set; } =
        (_, _) => null;

    public AgentReverseHandlers Build()
    {
        return new AgentReverseHandlers
        {
            ReadTextFile = path =>
            {
                if (!File.Exists(path)) return Task.FromResult<string?>(null);
                return Task.FromResult<string?>(File.ReadAllText(path));
            },
            WriteTextFile = (path, content) =>
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, content);
                return Task.CompletedTask;
            },
            RequestPermission = (toolName, description, options) =>
            {
                var ids = options.Select(o => o.Id).ToList();
                lock (PermissionCalls) PermissionCalls.Add((toolName, ids));
                return Task.FromResult(PermissionResponder?.Invoke(toolName, options));
            },
            Elicitation = _ => Task.FromResult<JsonObject?>(new JsonObject
            {
                ["action"] = "accept",
                ["content"] = new JsonObject(),
            }),
        };
    }
}

// ───────────────────────────── harness ─────────────────────────────

internal static class TestHarness
{
    /// <summary>定位 server 根（含 ChatACP.WorkerServer.slnx 的目录）。
    /// 优先 env CHATACP_SERVER_ROOT（scratch 运行可注入），随后从程序集目录与 cwd 上溯。</summary>
    public static string FindServerRoot()
    {
        var fromEnv = Environment.GetEnvironmentVariable("CHATACP_SERVER_ROOT");
        if (!string.IsNullOrEmpty(fromEnv) && File.Exists(Path.Combine(fromEnv, "ChatACP.WorkerServer.slnx")))
            return Path.GetFullPath(fromEnv);

        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "ChatACP.WorkerServer.slnx"))) return dir.FullName;
                dir = dir.Parent;
            }
        }
        throw new InvalidOperationException("server root (ChatACP.WorkerServer.slnx) not found");
    }

    public static string EchoAgentPath()
    {
        var path = Path.Combine(FindServerRoot(), "tests", "TestAgent", "echo-agent.mjs");
        Assert.True(File.Exists(path), $"echo-agent.mjs not found at {path}");
        return path;
    }

    public static string MediaMcpDir()
    {
        // 优先 ChatACP 扩展的 media/mcp（v2 并行期）；找不到回退本仓库 vendored thirdparty/mcp。
        var chatacp = Path.GetFullPath(Path.Combine(FindServerRoot(), "..", "media", "mcp"));
        if (Directory.Exists(chatacp)) return chatacp;
        var vendored = Path.GetFullPath(Path.Combine(FindServerRoot(), "thirdparty", "mcp"));
        Assert.True(Directory.Exists(vendored), $"media/mcp not found at {chatacp}, and vendored mcp not found at {vendored}");
        return vendored;
    }

    /// <summary>node.exe 绝对路径；找不到返回 null（测试跳过）。</summary>
    public static string? FindNodeExe()
    {
        try
        {
            var psi = new ProcessStartInfo("where", "node")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var stdout = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(5000);
            if (proc.ExitCode != 0) return null;
            var first = stdout.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return string.IsNullOrWhiteSpace(first) ? null : first.Trim();
        }
        catch
        {
            return null;
        }
    }

    public sealed record ManagerFixture(AgentManager Manager, StubEventSink Sink, string WorkspaceDir)
    {
        public Task<JsonObject> PromptAsync(string sessionId, string text, int timeoutMs = 60_000) =>
            Manager.PromptAsync(sessionId, text, CancellationToken.None).WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
    }

    /// <summary>构造 AgentManager（temp workspace + echo agent entry + 默认 handlers）。</summary>
    public static ManagerFixture CreateEchoManager(
        AgentEntry? entry = null,
        StubHandlers? handlers = null,
        StubAgentsConfig? config = null,
        string? workspaceDir = null,
        string workerId = "w_e2e0001")
    {
        workspaceDir ??= Path.Combine(Path.GetTempPath(), "chatacp-acp-e2e-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(workspaceDir);
        entry ??= new AgentEntry
        {
            Name = "echo",
            Command = "node",
            Args = [EchoAgentPath()],
        };
        config ??= new StubAgentsConfig();
        var sink = new StubEventSink();
        var manager = new AgentManager(new AgentManagerOptions
        {
            Entry = entry,
            WorkerId = workerId,
            WorkspaceId = "ws_test",
            WorkspacePath = workspaceDir,
            Sink = sink,
            Handlers = (handlers ?? new StubHandlers()).Build(),
            Config = config,
            McpDir = MediaMcpDir(),
        });
        return new ManagerFixture(manager, sink, workspaceDir);
    }

    /// <summary>收集 OnUpdate 事件文本（agent_message_chunk content.text 拼接）。</summary>
    public static (List<AgentUpdateEvent> Events, Func<string> JoinedText) CollectUpdates(IAgentManager manager)
    {
        var events = new List<AgentUpdateEvent>();
        manager.OnUpdate += ev =>
        {
            lock (events) events.Add(ev);
        };
        string Join()
        {
            lock (events)
            {
                var sb = new System.Text.StringBuilder();
                foreach (var ev in events)
                {
                    if (ev.Params["update"] is not JsonObject u) continue;
                    var kind = u["sessionUpdate"]?.GetValue<string>();
                    if (kind is not ("agent_message_chunk" or "agent_thought_chunk")) continue;
                    if (u["content"] is JsonObject content && content["text"] is JsonValue v &&
                        v.TryGetValue<string>(out var t))
                    {
                        sb.Append(t);
                    }
                }
                return sb.ToString();
            }
        }
        return (events, Join);
    }
}
