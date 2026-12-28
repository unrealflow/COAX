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
/// 回合结束后左栏会话行必须回到 Idle：
/// <c>OnTurnCompleted</c> 在回合槽释放前触发整表刷新，那一刻快照成 Running；
/// 槽释放后的 <c>OnTurnBusyChanged</c> 要按真实忙碌态补刷会话行（否则一直停在 Running）。
/// </summary>
[Collection("hibernation-serial")]
public sealed class SessionTabBusyRefreshTests
{
    [Fact]
    public void Slot_Release_Repaints_Session_Row_From_Running_To_Idle()
    {
        using var harness = new Harness();
        var runtime = harness.Runtime;
        Assert.True(runtime.TryBeginTurn(out var token));

        // 持槽期间 OnTurnCompleted 的整表刷新把会话行快照成 Running（生产时序）。
        harness.Vm.OnTurnCompleted(runtime, new GrokPromptResult(
            "end_turn", "latch", null, null, null, null, new JsonObject()));
        var row = harness.Vm.SessionTabs.Single(r => r.LocalId == "latch");
        Assert.True(row.IsBusy);
        Assert.Equal("Running", row.Status);
        Assert.True(harness.Vm.IsBusy);

        // 槽释放后的收口：页头与会话行都必须按 Busy=false 重写。
        Assert.True(runtime.EndTurn(token));
        harness.Vm.OnTurnBusyChanged(runtime);

        Assert.False(row.IsBusy);
        Assert.Equal("Idle", row.Status);
        Assert.False(harness.Vm.IsBusy);
    }

    [Fact]
    public void Failed_Turn_Row_Shows_Error_After_Release()
    {
        using var harness = new Harness();
        var runtime = harness.Runtime;
        Assert.True(runtime.TryBeginTurn(out var token));
        runtime.StatusState = "error";

        Assert.True(runtime.EndTurn(token));
        harness.Vm.OnTurnBusyChanged(runtime);

        var row = harness.Vm.SessionTabs.Single(r => r.LocalId == "latch");
        Assert.False(row.IsBusy);
        Assert.Equal("Error", row.Status);
    }

    private sealed class Harness : IDisposable
    {
        private readonly string _dir;

        public Harness()
        {
            _dir = Path.Combine(Path.GetTempPath(), "coax-tab-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            Vm = new MainWindowViewModel(cwd: _dir, ui: new SynchronousUiDispatcher(), scheduler: new ManualUiScheduler());
            Runtime = new SessionRuntime(new SynchronousUiDispatcher())
            {
                LocalId = "latch",
                Workspace = Vm.State,
                Session = new GrokSession(new GrokSessionOptions { Cwd = _dir }),
            };
            Runtime.SetSessionId("latch");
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
