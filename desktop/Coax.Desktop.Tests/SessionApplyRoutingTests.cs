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
/// 渲染目标显式化回归：向非活动会话 Apply 一条更新，行只进它自己的集合，活动会话不受影响。
/// </summary>
[Collection("hibernation-serial")]
public sealed class SessionApplyRoutingTests
{
    [Fact]
    public async Task Apply_To_Background_Session_Does_Not_Touch_Active_Rows()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-apply-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        MainWindowViewModel? vm = null;
        try
        {
            var ui = new SynchronousUiDispatcher();
            vm = new MainWindowViewModel(cwd: dir, ui: ui, scheduler: new ManualUiScheduler());
            var active = new SessionRuntime(ui)
            {
                LocalId = "active",
                Workspace = vm.State,
                Session = new GrokSession(new GrokSessionOptions { Cwd = dir }),
            };
            active.SetSessionId("fg");
            vm.RegisterRuntime(vm.State, active);
            var background = new SessionRuntime(ui)
            {
                LocalId = "background",
                Workspace = vm.State,
                Session = new GrokSession(new GrokSessionOptions { Cwd = dir }),
            };
            background.SetSessionId("bg");
            vm.RegisterRuntime(vm.State, background);
            await Task.CompletedTask;

            vm.ApplyUpdate(background, AssistantUpdate("后台正文", "bg"));

            Assert.Single(background.Rows);
            Assert.Equal("后台正文", background.Rows.OfType<AssistantRow>().Single().Text);
            Assert.Empty(active.Rows);

            vm.ApplyUpdate(active, AssistantUpdate("前台正文", "fg"));

            Assert.Equal("前台正文", active.Rows.OfType<AssistantRow>().Single().Text);
            Assert.Single(background.Rows);
        }
        finally
        {
            vm?.DetachSharedEvents();
            try { Directory.Delete(dir, true); } catch (Exception) { /* 临时目录 */ }
        }
    }

    private static GrokUpdate AssistantUpdate(string text, string sessionId) => GrokUpdate.Parse(new JsonObject
    {
        ["sessionId"] = sessionId,
        ["update"] = new JsonObject
        {
            ["sessionUpdate"] = "agent_message_chunk",
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
        },
    });
}
