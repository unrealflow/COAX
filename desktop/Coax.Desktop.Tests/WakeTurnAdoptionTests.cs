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
/// 后台任务 auto-wake 回归：grok 在回合结束后注入合成 user prompt（<c>hideFromScrollback</c>）
/// 并自行开一轮客户端从未发起的回合。该回合必须占住回合槽（停止键 / 运行态可见），
/// 由它自己的 <c>turn_completed</c> 释放；回放、已有回合在飞、非注入块都不能占槽。
/// </summary>
[Collection("hibernation-serial")]
public sealed class WakeTurnAdoptionTests
{
    [Fact]
    public void Injected_Chunk_Occupies_Turn_Slot_And_Turn_Completed_Releases_It()
    {
        using var harness = new Harness();
        var vm = harness.Vm;
        var runtime = harness.Runtime;

        Assert.False(runtime.Busy);

        vm.ApplyUpdate(runtime, InjectedUpdate("wake-1"));

        Assert.Contains(runtime.Rows, row => row is UserRow);
        Assert.True(runtime.Busy);
        Assert.NotEqual(0, runtime.WakeTurnToken);
        Assert.True(vm.IsBusy);
        Assert.Equal("Working", runtime.StatusPill);

        vm.ApplyUpdate(runtime, TurnCompletedUpdate("cancelled"));

        Assert.False(runtime.Busy);
        Assert.Equal(0, runtime.WakeTurnToken);
        Assert.False(vm.IsBusy);
        Assert.Equal("Ready", runtime.StatusPill);
    }

    [Fact]
    public void Echo_Of_Client_Prompt_Does_Not_Adopt_A_Wake_Turn()
    {
        using var harness = new Harness();
        var runtime = harness.Runtime;

        harness.Vm.ApplyUpdate(runtime, UserUpdate("plain echo", injected: false));

        Assert.Single(runtime.Rows);
        Assert.False(runtime.Busy);
        Assert.Equal(0, runtime.WakeTurnToken);
    }

    [Fact]
    public void Injected_Chunk_During_An_Owned_Turn_Does_Not_Take_A_Second_Slot()
    {
        using var harness = new Harness();
        var runtime = harness.Runtime;
        Assert.True(runtime.TryBeginTurn(out var ownToken));

        harness.Vm.ApplyUpdate(runtime, InjectedUpdate("wake-2"));

        Assert.True(runtime.Busy);
        Assert.Equal(0, runtime.WakeTurnToken);

        // 这条 turn_completed 不是 wake 回合的：不能释放客户端自己占的槽。
        harness.Vm.ApplyUpdate(runtime, TurnCompletedUpdate("end_turn"));
        Assert.True(runtime.Busy);

        Assert.True(runtime.EndTurn(ownToken));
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
        Assert.Equal(0, runtime.WakeTurnToken);
    }

    private static GrokUpdate InjectedUpdate(string text) => UserUpdate(text, injected: true);

    private static GrokUpdate UserUpdate(string text, bool injected, string sessionId = "wake") => GrokUpdate.Parse(new JsonObject
    {
        ["sessionId"] = sessionId,
        ["update"] = new JsonObject
        {
            ["sessionUpdate"] = "user_message_chunk",
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
            ["_meta"] = injected
                ? new JsonObject { ["hideFromScrollback"] = true, ["syntheticPrompt"] = true, ["promptIndex"] = 1 }
                : new JsonObject(),
        },
    });

    private static GrokUpdate TurnCompletedUpdate(string stopReason) => GrokUpdate.Parse(new JsonObject
    {
        ["sessionId"] = "wake",
        ["update"] = new JsonObject
        {
            ["sessionUpdate"] = "turn_completed",
            ["stop_reason"] = stopReason,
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
