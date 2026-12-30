using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Coax.Acp;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// agent 自发回合（后台任务 auto-wake、其他订阅者的 prompt）的运行态回归：
/// grok 在客户端没有发 prompt 时也会开回合（注入合成 user 块 / 广播别人的 prompt），
/// 这些回合必须用独立锁存计入忙碌态（停止键 / 运行态可见），由它自己的
/// <c>turn_completed</c> 按 prompt_id 释放；本端回合槽与锁存互不覆盖。
/// </summary>
[Collection("hibernation-serial")]
public sealed class WakeTurnAdoptionTests
{
    [Fact]
    public void Injected_Chunk_Adopts_A_Wake_Turn_And_Synthetic_Terminal_Releases_It()
    {
        using var harness = new Harness();
        var vm = harness.Vm;
        var runtime = harness.Runtime;

        Assert.False(runtime.Busy);

        vm.ApplyUpdate(runtime, InjectedUpdate("wake-1"));

        Assert.Contains(runtime.Rows, row => row is UserRow);
        Assert.True(runtime.Busy);
        Assert.Equal("injected1", runtime.WakeTurnId);
        Assert.False(runtime.HasTurnSlot);
        Assert.True(vm.IsBusy);
        Assert.Equal("Working", runtime.StatusPill);

        // 合成 prompt 的终态 prompt_id 与替身 id 不同，但带合成前缀，必须释放。
        vm.ApplyUpdate(runtime, TurnCompletedUpdate("cancelled", "task-completed-term-9"));

        Assert.False(runtime.Busy);
        Assert.Null(runtime.WakeTurnId);
        Assert.False(vm.IsBusy);
        Assert.Equal("Ready", runtime.StatusPill);
    }

    [Fact]
    public void Terminal_Of_Another_Prompt_Does_Not_Release_The_Wake_Turn()
    {
        using var harness = new Harness();
        var vm = harness.Vm;
        var runtime = harness.Runtime;

        vm.ApplyUpdate(runtime, InjectedUpdate("wake-7", promptId: "wake-7"));
        Assert.Equal("wake-7", runtime.WakeTurnId);

        // 客户端自己回合的终态：不得清掉 wake 锁存。
        vm.ApplyUpdate(runtime, TurnCompletedUpdate("end_turn", "client-42"));
        Assert.True(runtime.Busy);
        Assert.Equal("wake-7", runtime.WakeTurnId);

        vm.ApplyUpdate(runtime, TurnCompletedUpdate("end_turn", "wake-7"));
        Assert.False(runtime.Busy);
        Assert.Null(runtime.WakeTurnId);
    }

    [Fact]
    public void Injected_Chunk_During_An_Owned_Turn_Keeps_An_Independent_Wake_Hold()
    {
        using var harness = new Harness();
        var vm = harness.Vm;
        var runtime = harness.Runtime;
        Assert.True(runtime.TryBeginTurn(out var ownToken));

        vm.ApplyUpdate(runtime, InjectedUpdate("wake-2"));

        Assert.True(runtime.Busy);
        Assert.Equal("injected1", runtime.WakeTurnId);
        Assert.True(runtime.HasTurnSlot);

        // 本端回合先收尾：锁存仍在，运行态不回 Ready。
        Assert.True(runtime.EndTurn(ownToken));
        Assert.True(runtime.Busy);

        vm.ApplyUpdate(runtime, TurnCompletedUpdate("cancelled", "task-completed-term-9"));
        Assert.False(runtime.Busy);
        Assert.Null(runtime.WakeTurnId);
    }

    [Fact]
    public void External_User_Chunk_Outside_Own_Prompt_Adopts_A_Wake_Turn()
    {
        using var harness = new Harness();
        var vm = harness.Vm;
        var runtime = harness.Runtime;

        // 其他订阅者 / 窗口发出的 prompt：没有 hideFromScrollback，也不是本端回显。
        vm.ApplyUpdate(runtime, UserUpdate("from another window", injected: false));

        Assert.True(runtime.Busy);
        Assert.NotNull(runtime.WakeTurnId);
        Assert.Equal(UserRowSource.User, runtime.Rows.OfType<UserRow>().Single().Source);
    }

    [Fact]
    public void Echo_Of_Client_Prompt_Is_Not_Adopted()
    {
        using var harness = new Harness();
        var vm = harness.Vm;
        var runtime = harness.Runtime;
        Assert.True(runtime.TryBeginTurn(out var ownToken));

        vm.ApplyUpdate(runtime, UserUpdate("plain echo", injected: false));

        Assert.True(runtime.Busy); // 回合槽仍由本端持有
        Assert.Null(runtime.WakeTurnId);
        Assert.Empty(runtime.Rows.OfType<UserRow>());

        Assert.True(runtime.EndTurn(ownToken));
        Assert.False(runtime.Busy);
    }

    [Fact]
    public void Injected_Chunk_Upgrades_Fallback_Id_To_The_Turn_PromptId()
    {
        using var harness = new Harness();
        var vm = harness.Vm;
        var runtime = harness.Runtime;

        vm.ApplyUpdate(runtime, InjectedUpdate("wake-3"));
        Assert.Equal("injected1", runtime.WakeTurnId);

        // 后续帧带真实 promptId：替身 id 升级，终态才能对上。
        vm.ApplyUpdate(runtime, ThoughtUpdate("working", promptId: "turn-88"));
        Assert.Equal("turn-88", runtime.WakeTurnId);

        vm.ApplyUpdate(runtime, TurnCompletedUpdate("end_turn", "turn-88"));
        Assert.False(runtime.Busy);
    }

    [Fact]
    public void Replayed_Injected_Chunk_Does_Not_Adopt_A_Wake_Turn()
    {
        using var harness = new Harness();
        var runtime = harness.Runtime;
        runtime.Replaying = true;

        harness.Vm.ApplyUpdate(runtime, InjectedUpdate("wake-replay"));

        Assert.False(runtime.Busy);
        Assert.Null(runtime.WakeTurnId);
    }

    [Fact]
    public void Stale_Wake_Hold_Is_Released_After_Idle_Timeout()
    {
        using var harness = new Harness();
        var vm = harness.Vm;
        var runtime = harness.Runtime;

        vm.ApplyUpdate(runtime, InjectedUpdate("wake-stale"));
        Assert.True(runtime.Busy);

        runtime.WakeTurnSeenTicks = Environment.TickCount64 - 16 * 60 * 1000;
        vm.ExpireWakeHoldForTest(runtime);

        Assert.False(runtime.Busy);
        Assert.Null(runtime.WakeTurnId);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public void Notification_Channel_Turn_Completed_Releases_The_Wake_Turn()
    {
        using var harness = new Harness();
        var vm = harness.Vm;
        var runtime = harness.Runtime;

        vm.ApplyUpdate(runtime, InjectedUpdate("wake-9", promptId: "wake-9"));
        Assert.True(runtime.Busy);

        vm.ApplyNotification(new GrokSessionNotification(
            "turn_completed", "wake", "wake-9", "cancelled", null, new JsonObject()), runtime);

        Assert.False(runtime.Busy);
        Assert.Null(runtime.WakeTurnId);
    }

    private static GrokUpdate InjectedUpdate(string text, string? promptId = null) =>
        UserUpdate(text, injected: true, promptId: promptId);

    private static GrokUpdate UserUpdate(string text, bool injected, string? promptId = null,
        string sessionId = "wake") => GrokUpdate.Parse(new JsonObject
    {
        ["sessionId"] = sessionId,
        ["update"] = new JsonObject
        {
            ["sessionUpdate"] = "user_message_chunk",
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
            ["_meta"] = injected
                ? new JsonObject
                {
                    ["hideFromScrollback"] = true,
                    ["syntheticPrompt"] = true,
                    ["promptIndex"] = 1,
                    ["promptId"] = promptId,
                }
                : new JsonObject { ["promptId"] = promptId },
        },
    });

    private static GrokUpdate ThoughtUpdate(string text, string? promptId) => GrokUpdate.Parse(new JsonObject
    {
        ["sessionId"] = "wake",
        ["update"] = new JsonObject
        {
            ["sessionUpdate"] = "agent_thought_chunk",
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
            ["_meta"] = new JsonObject { ["promptId"] = promptId },
        },
    });

    private static GrokUpdate TurnCompletedUpdate(string stopReason, string? promptId = null) => GrokUpdate.Parse(new JsonObject
    {
        ["sessionId"] = "wake",
        ["update"] = new JsonObject
        {
            ["sessionUpdate"] = "turn_completed",
            ["stop_reason"] = stopReason,
            ["prompt_id"] = promptId,
        },
    });

    private sealed class Harness : IDisposable
    {
        private readonly string _dir;

        public Harness()
        {
            _dir = Path.Combine(Path.GetTempPath(), "coax-wake-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            Vm = new MainWindowViewModel(cwd: _dir, ui: new SynchronousUiDispatcher(), scheduler: new ManualUiScheduler());
            Runtime = new SessionRuntime(new SynchronousUiDispatcher())
            {
                LocalId = "wake",
                Workspace = Vm.State,
                Session = new GrokSession(new GrokSessionOptions { Cwd = _dir }),
            };
            Runtime.SetSessionId("wake");
            Vm.RegisterRuntime(Vm.State, Runtime);
            Vm.ActivateSession(Runtime);
        }

        public MainWindowViewModel Vm { get; }

        public SessionRuntime Runtime { get; }

        public void Dispose()
        {
            Vm.DetachSharedEvents();
            try { Directory.Delete(_dir, true); } catch (Exception) { /* 临时目录 */ }
        }
    }
}
