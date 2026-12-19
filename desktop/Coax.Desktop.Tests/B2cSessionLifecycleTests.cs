using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B2-6 C-20 / C-22：CreateAsync 注册阶段失败走统一清理（解绑、释放额度、从列表移除、错误可见化），
/// leader 归属存储按运行时所属工作区解析（跨工作区不落到活动工作区的 store）。
/// </summary>
public sealed class B2cSessionLifecycleTests
{
    [Fact]
    public async Task CreateAsync_Failure_In_Register_Runs_Unified_Cleanup()
    {
        var root = Path.Combine(Path.GetTempPath(), "coax-b2c-lifecycle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var previousLimit = ProcessBudget.Shared.Limit;
        var previousByteLimit = ProcessBudget.Shared.ByteLimit;
        ProcessBudget.Shared.Limit = 6;
        ProcessBudget.Shared.ByteLimit = 0;
        try
        {
            var agentsBefore = ProcessBudget.Shared.Agents;
            var bytesBefore = ProcessBudget.Shared.ReservedBytes;
            var workspace = new WorkspaceState
            {
                Cwd = root,
                WorkspaceId = "b2c-ws",
                Automation = null!,
                Vpn = null!,
            };
            var state = new CleanupHostState { Workspace = workspace };
            var proxy = DispatchProxy.Create<ISessionControllerHost, CleanupHostProxy>();
            var host = (CleanupHostProxy)(object)proxy;
            host.State = state;

            var runtime = await SessionController.CreateAsync(proxy, workspace, loadSessionId: null, title: "t");

            Assert.Null(runtime);
            var calls = host.State.Calls;
            // try 前移覆盖 RegisterRuntime：失败后统一清理按顺序执行。
            Assert.Contains("RegisterRuntime", calls);
            var unhook = calls.IndexOf("UnhookSession");
            var release = calls.IndexOf("ReleaseLeaderSession");
            var detach = calls.IndexOf("DetachFailedRuntimeAsync");
            var failed = calls.IndexOf("OnSessionStartFailed");
            Assert.True(unhook >= 0, string.Join(",", calls));
            Assert.True(release > unhook, string.Join(",", calls));
            Assert.True(detach > release, string.Join(",", calls));
            Assert.True(failed > detach, string.Join(",", calls));
            Assert.True(host.State.Registered is not null);
            Assert.DoesNotContain(host.State.Registered!, workspace.Sessions);
            Assert.True(host.State.Registered!.PendingUpdatesClosed);
            // 进程额度与内存租约归还。
            Assert.Equal(agentsBefore, ProcessBudget.Shared.Agents);
            Assert.Equal(bytesBefore, ProcessBudget.Shared.ReservedBytes);
        }
        finally
        {
            ProcessBudget.Shared.Limit = previousLimit;
            ProcessBudget.Shared.ByteLimit = previousByteLimit;
            try { Directory.Delete(root, true); } catch (Exception) { /* 测试清理 */ }
        }
    }

    [Fact]
    public void Leader_Claim_Store_Resolves_By_Runtime_Workspace()
    {
        var activeStore = new LeaderSessionClaimStore("win-active");
        var backgroundStore = new LeaderSessionClaimStore("win-background");
        var active = new WorkspaceState { Cwd = "C:\\active", WorkspaceId = "active", Automation = null!, Vpn = null!, LeaderClaims = activeStore };
        var background = new WorkspaceState { Cwd = "C:\\background", WorkspaceId = "background", Automation = null!, Vpn = null!, LeaderClaims = backgroundStore };
        var runtime = new SessionRuntime { LocalId = "session-bg", Workspace = background };

        Assert.Same(backgroundStore, MainWindowViewModel.ResolveLeaderClaimStore(runtime, active));

        // runtime 明确绑定 store 时优先 runtime 自己的 store；缺失时回退到活动工作区。
        runtime.LeaderClaims = activeStore;
        Assert.Same(activeStore, MainWindowViewModel.ResolveLeaderClaimStore(runtime, active));
        runtime.LeaderClaims = null;
        runtime.Workspace = null;
        Assert.Same(activeStore, MainWindowViewModel.ResolveLeaderClaimStore(runtime, active));
    }

    [Fact]
    public async Task NotClaimed_Loaded_Session_Skips_Cancel_After_Claim()
    {
        var session = new GrokSession(new GrokSessionOptions { Cwd = Path.GetTempPath() });
        typeof(GrokSession)
            .GetField("_leaderAddress", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session, "fake-pipe");
        typeof(GrokSession)
            .GetProperty(nameof(GrokSession.SessionId), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(session, "sid-claim-test");
        var logs = new List<string>();
        session.Log += message => { lock (logs) logs.Add(message); };
        var workspace = new WorkspaceState
        {
            Cwd = Path.GetTempPath(),
            WorkspaceId = "b2c-claim-ws",
            Automation = null!,
            Vpn = null!,
        };
        var state = new CleanupHostState { Workspace = workspace, ClaimResult = false };
        var proxy = DispatchProxy.Create<ISessionControllerHost, CleanupHostProxy>();
        var host = (CleanupHostProxy)(object)proxy;
        host.State = state;
        var runtime = new SessionRuntime { LocalId = "local-claim", Session = session, SessionId = "sid-claim-test" };

        var claimed = await SessionController.ClaimLeaderForLoadedSessionAsync(proxy, runtime);
        Assert.False(claimed);
        Assert.Contains("ClaimLeaderSession", state.Calls);
        Assert.Contains("PostAgentLog", state.Calls);

        // 未取得属主：CreateAsync / LoadAsync 的载入门禁不得发 session/cancel。
        Assert.False(await SessionController.SettleLoadedTurnIfClaimedAsync(proxy, runtime, claimed));
        Assert.DoesNotContain(logs, line => line.Contains("session/cancel", StringComparison.Ordinal));

        // 对照组：claimed=true 会发 session/cancel，确认检测路径有效。
        Assert.True(await SessionController.SettleLoadedTurnIfClaimedAsync(proxy, runtime, claimed: true));
        Assert.Contains(logs, line => line.Contains("session/cancel", StringComparison.Ordinal));
        await session.DisposeAsync();
    }

    [Fact]
    public void Leader_Claims_With_Same_LocalId_Stay_Isolated_Per_Workspace()
    {
        var root = Path.Combine(Path.GetTempPath(), "coax-claims-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            var storeA = new LeaderSessionClaimStore("win-a", rootDir: Path.Combine(root, "a"));
            var storeB = new LeaderSessionClaimStore("win-b", rootDir: Path.Combine(root, "b"));
            var wsA = new WorkspaceState
            {
                Cwd = root, WorkspaceId = "ws-a", Automation = null!, Vpn = null!, LeaderClaims = storeA,
            };
            var wsB = new WorkspaceState
            {
                Cwd = root, WorkspaceId = "ws-b", Automation = null!, Vpn = null!, LeaderClaims = storeB,
            };
            var rtA = new SessionRuntime { LocalId = "same-local", Workspace = wsA };
            var rtB = new SessionRuntime { LocalId = "same-local", Workspace = wsB };

            // 即使活动工作区是另一侧，运行时也按自己所属工作区取归属表（同名 LocalId 不串）。
            Assert.Same(storeA, MainWindowViewModel.ResolveLeaderClaimStore(rtA, wsB));
            Assert.Same(storeB, MainWindowViewModel.ResolveLeaderClaimStore(rtB, wsA));

            var owned = storeA.ClaimOwner("sid-same", root);
            Assert.Equal("win-a", owned.Owner?.WindowId);
            Assert.Null(storeB.Read("sid-same", root));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (Exception) { /* 测试清理 */ }
        }
    }

    public sealed class CleanupHostState
    {
        public List<string> Calls { get; } = [];
        public WorkspaceState? Workspace { get; set; }
        public SessionRuntime? Registered { get; set; }
        public bool ClaimResult { get; set; } = true;
    }

    public class CleanupHostProxy : DispatchProxy
    {
        public CleanupHostState State { get; set; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod?.Name ?? "";
            lock (State.Calls) State.Calls.Add(name);
            switch (name)
            {
                case "get_Workspace":
                    return State.Workspace;
                case "get_CurrentAgentPreset":
                    return null;
                case "get_AgentText":
                    return "agent";
                case "get_AutoContinueEnabled":
                    return false;
                case "EnforceSessionCapAsync":
                    return Task.FromResult(true);
                case "BuildLaunchProfile":
                    return new GrokSessionOptions { Cwd = State.Workspace?.Cwd ?? Path.GetTempPath() };
                case "NextSessionLocalId":
                    return "session-1";
                case "RegisterRuntime":
                    State.Registered = args?[1] as SessionRuntime;
                    (State.Workspace ??= args?[0] as WorkspaceState)?.Sessions.Add(State.Registered!);
                    throw new InvalidOperationException("injected register failure");
                case "DetachFailedRuntimeAsync":
                    if (args is { Length: >= 2 } && args[0] is WorkspaceState ws && args[1] is SessionRuntime rt)
                        ws.Sessions.Remove(rt);
                    return Task.CompletedTask;
                case "RestoreReclaimedRuntimeAsync":
                case "RetireReplacedRuntimeAsync":
                case "RefreshBillingAsync":
                case "RefreshHistoryIfOpenAsync":
                case "ApplySessionReadyAsync":
                case "EnsureServicesAsync":
                case "OnSessionStartFailed":
                case "UnhookSession":
                case "ReleaseLeaderSession":
                case "PostAgentLog":
                case "RememberAgentPreset":
                case "DetachReplacingRuntime":
                case "SetMcpSessionSummary":
                    return targetMethod!.ReturnType == typeof(Task) ? Task.CompletedTask : null;
                case "BuildSessionMcpServers":
                    return Array.Empty<System.Text.Json.Nodes.JsonObject>();
                case "ClaimLeaderSession":
                    return State.ClaimResult;
            }
            var returnType = targetMethod?.ReturnType;
            if (returnType == typeof(Task)) return Task.CompletedTask;
            if (returnType == typeof(Task<bool>)) return Task.FromResult(false);
            if (returnType == typeof(bool)) return false;
            if (returnType == typeof(int)) return -1;
            if (returnType == typeof(string)) return "";
            return null;
        }
    }
}
