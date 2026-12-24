using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using Coax.Acp;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// C1 子代理时间线：子会话（child session id）的流只进子代理卡片，主会话流与档案一条都不进。
/// 网络层（<see cref="GrokSession"/>）与视图模型两层各断言一次。
/// </summary>
[Collection("hibernation-serial")]
public sealed class SubagentChildRoutingTests
{
    [Fact]
    public async Task Session_Routes_Child_Frames_To_Card_Event_And_Not_Main_Stream()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-subchild-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        await using var session = NewSession(dir);
        try
        {
            SetSessionId(session, "parent-1");
            // 档案层：订阅 Appended 后才会保留条目（否则记录器是纯写穿通道）。
            session.Transcript.Appended += _ => { };
            var child = new List<(string Id, GrokUpdate Update)>();
            var main = new List<GrokUpdate>();
            session.ChildSessionUpdate += (id, update) => child.Add((id, update));
            session.Update += update => main.Add(update);

            // 1) spawn 之前，child 会话的帧就是外部会话：两层都不收。
            session.OnNotification(GrokProtocol.SessionUpdate, ChildFrame("child-early", "agent_thought_chunk", "早到"));
            Assert.Empty(child);
            Assert.Empty(main);

            // 2) spawn 通知登记 child session id（父会话通道）。
            session.OnNotification(GrokProtocol.SessionNotification, SpawnNote("sub-a", "child-a"));
            Assert.Empty(main);

            // 3) 子会话的流只走 ChildSessionUpdate：主 Update 不触发、档案不记录。
            session.OnNotification(GrokProtocol.SessionUpdate, ChildFrame("child-a", "agent_thought_chunk", "子代理思考"));
            session.OnNotification(GrokProtocol.SessionUpdate, ChildFrame("child-a", "agent_message_chunk", "子代理正文"));
            Assert.Equal(2, child.Count);
            Assert.All(child, item => Assert.Equal("child-a", item.Id));
            Assert.Equal(["子代理思考", "子代理正文"], child.Select(item => item.Update.Text ?? "").ToArray());
            Assert.Empty(main);
            Assert.Empty(session.Transcript.Entries);

            // 4) 对照组：父会话自己的帧照旧进主 Update 与档案，证明上面的「空」不是记录器没开。
            session.OnNotification(GrokProtocol.SessionUpdate,
                ChildFrame("parent-1", "agent_message_chunk", "主会话正文"));
            Assert.Single(main);
            Assert.Single(session.Transcript.Entries);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { /* 临时目录 */ }
        }
    }

    [Fact]
    public async Task ViewModel_Child_Frames_Only_Touch_The_Subagent_Spectator()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-subcard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        MainWindowViewModel? vm = null;
        await using var session = NewSession(dir);
        try
        {
            var ui = new SynchronousUiDispatcher();
            vm = new MainWindowViewModel(cwd: dir, ui: ui, scheduler: new ManualUiScheduler());
            var runtime = new SessionRuntime(ui)
            {
                LocalId = "subagent-card",
                Workspace = vm.State,
                Session = session,
            };
            runtime.SetSessionId("parent-1");
            // 网络层同样以父会话 id 落定，否则 spawn 通知会被当成外部会话丢掉。
            SetSessionId(session, "parent-1");
            vm.RegisterRuntime(vm.State, runtime);
            vm.HookSession(runtime);

            session.OnNotification(GrokProtocol.SessionNotification, SpawnNote("sub-a", "child-a", "核对折叠"));
            var row = Assert.Single(runtime.Rows.OfType<ToolRow>());
            Assert.Equal("subagent", row.KindTag);
            Assert.True(runtime.SubagentSpectators.TryGetValue("child-a", out var spectator));
            Assert.Same(row, spectator!.Row);
            Assert.Equal(row.CallId, spectator.ToolLineId);

            var rowsBefore = runtime.Rows.Count;
            session.OnNotification(GrokProtocol.SessionUpdate, ChildFrame("child-a", "user_message_chunk", "核对输入"));
            session.OnNotification(GrokProtocol.SessionUpdate, ChildFrame("child-a", "agent_thought_chunk", "子代理思考"));
            session.OnNotification(GrokProtocol.SessionUpdate, ChildFrame("child-a", "agent_message_chunk", "子代理正文"));
            session.OnNotification(GrokProtocol.SessionUpdate, ChildToolCall("child-a", "child-read-1", "read_file",
                "in_progress", "a.cs"));
            session.OnNotification(GrokProtocol.SessionUpdate, ChildToolCall("child-a", "child-read-1", "read_file",
                "completed", "a.cs"));
            session.OnNotification(GrokProtocol.SessionNotification, FinishNote("sub-a", "child-a", "结论已核对"));

            // 主会话行数不变；子正文没有变成任何主会话行，也不内联进工具行。
            Assert.Equal(rowsBefore, runtime.Rows.Count);
            Assert.DoesNotContain(runtime.Rows, r => r is AssistantRow or ThoughtRow or UserRow);
            Assert.Equal(0, runtime.SubagentFramesUnrouted);
            Assert.Empty(row.Sections);
            Assert.False(row.IsFoldable);

            // 时间线按到达顺序：输入 → 思考 → 正文 → 工具，进度插在结果之前。
            var messages = spectator.Model.BuildMessages();
            Assert.Equal(["message", "thought", "message", "tool", "message", "message"],
                messages.Select(m => m.Kind ?? "").ToArray());
            Assert.Equal("核对输入", messages[0].Text);
            Assert.Contains("子代理思考", messages[1].Text);
            Assert.Contains("子代理正文", messages[2].Text);
            Assert.Equal("read_file", messages[3].Label);
            Assert.Equal("completed", messages[3].Status);
            Assert.Contains("子工具 1 次", messages[4].Text);
            Assert.StartsWith("**Result**", messages[5].Text, StringComparison.Ordinal);
            Assert.Contains("结论已核对", messages[5].Text);

            // 工作台：条目出现在「旁观」列表，选中后主区按只读会话渲染（composer 收起）。
            vm.RefreshWorkersCommand.Execute(null);
            var entry = Assert.Single(vm.Spectators);
            Assert.Equal("spec_" + row.CallId, entry.Id);
            Assert.Equal("Subagent · 核对折叠", entry.Label);
            Assert.Equal("completed", entry.Status);
            Assert.False(vm.SpectatorHeadVisible);

            vm.SelectSpectatorCommand.Execute(entry);
            Assert.NotNull(vm.SelectedSpectator);
            Assert.True(vm.SpectatorHeadVisible);
            Assert.False(vm.WorkerComposerVisible);
            Assert.Null(vm.SelectedWorker);
            Assert.Contains(vm.WorkerTranscript, r => r is UserRow);
            Assert.Contains(vm.WorkerTranscript, r => r is ThoughtRow);
            Assert.Contains(vm.WorkerTranscript, r => r is ToolRow { KindTag: "read" });
            var assistantTexts = vm.WorkerTranscript.OfType<AssistantRow>().Select(a => a.Text).ToList();
            Assert.Contains(assistantTexts, text => text.Contains("结论已核对", StringComparison.Ordinal));

            // 主会话流里点子代理行：走同一条选中路径，并把工作台页签打开（ChatACP openSubagent）。
            vm.SelectedSpectatorId = null;
            vm.OpenWorkbenchSpectator(row);
            Assert.True(vm.DetailsOpen);
            Assert.False(vm.DetailsPickerOpen);
            Assert.Equal(0, vm.DetailsTab);
            Assert.True(vm.WorkbenchTabOpen);
            Assert.Equal(entry.Id, vm.SelectedSpectatorId);
        }
        finally
        {
            vm?.DetachSharedEvents();
            try { Directory.Delete(dir, true); } catch (Exception) { /* 临时目录 */ }
        }
    }

    [Fact]
    public async Task ViewModel_Spawn_Tool_Frame_Adds_No_Tool_Row_And_Live_Input_Comes_From_Child()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-subspawn-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        MainWindowViewModel? vm = null;
        await using var session = NewSession(dir);
        try
        {
            var ui = new SynchronousUiDispatcher();
            vm = new MainWindowViewModel(cwd: dir, ui: ui, scheduler: new ManualUiScheduler());
            var runtime = new SessionRuntime(ui)
            {
                LocalId = "subagent-spawn",
                Workspace = vm.State,
                Session = session,
            };
            runtime.SetSessionId("parent-1");
            SetSessionId(session, "parent-1");
            vm.RegisterRuntime(vm.State, runtime);
            vm.HookSession(runtime);

            // spawn 工具帧只做识别：不建普通工具行，也不暂存 prompt（实时输入由子会话回显）。
            vm.ApplyUpdate(runtime, GrokUpdate.Parse(SpawnToolFrame("call-spawn", "核对输入")));
            Assert.Empty(runtime.Rows);
            Assert.Empty(runtime.PendingSubagentSpawns);

            session.OnNotification(GrokProtocol.SessionNotification, SpawnNote("sub-a", "child-a", "核对输入"));
            var row = Assert.Single(runtime.Rows.OfType<ToolRow>());
            Assert.True(row.IsSubagentLink);

            session.OnNotification(GrokProtocol.SessionUpdate, ChildFrame("child-a", "user_message_chunk", "核对输入"));
            var messages = runtime.SubagentSpectators["child-a"].Model.BuildMessages();
            var input = Assert.Single(messages);
            Assert.Equal("user", input.Role);
            Assert.Equal("核对输入", input.Text);
        }
        finally
        {
            vm?.DetachSharedEvents();
            try { Directory.Delete(dir, true); } catch (Exception) { /* 临时目录 */ }
        }
    }

    private static GrokSession NewSession(string dir) => new(new GrokSessionOptions
    {
        Cwd = dir,
        LeaderEnabled = false,
        FsBridgeEnabled = false,
        TerminalBridgeEnabled = false,
    });

    private static void SetSessionId(GrokSession session, string sessionId) =>
        typeof(GrokSession).GetProperty(nameof(GrokSession.SessionId))!.SetValue(session, sessionId);

    private static JsonObject SpawnNote(string subagentId, string childSessionId, string description = "子代理") => new()
    {
        ["sessionId"] = "parent-1",
        ["update"] = new JsonObject
        {
            ["sessionUpdate"] = "subagent_spawned",
            ["subagent_id"] = subagentId,
            ["attempt_id"] = "att-1",
            ["parent_session_id"] = "parent-1",
            ["child_session_id"] = childSessionId,
            ["subagent_type"] = "explore",
            ["description"] = description,
        },
    };

    private static JsonObject FinishNote(string subagentId, string childSessionId, string output) => new()
    {
        ["sessionId"] = "parent-1",
        ["update"] = new JsonObject
        {
            ["sessionUpdate"] = "subagent_finished",
            ["subagent_id"] = subagentId,
            ["attempt_id"] = "att-1",
            ["parent_session_id"] = "parent-1",
            ["child_session_id"] = childSessionId,
            ["status"] = "completed",
            ["duration_ms"] = 4_200,
            ["tool_call_count"] = 1,
            ["tokens_used"] = 1_000,
            ["output"] = output,
        },
    };

    private static JsonObject SpawnToolFrame(string toolCallId, string description) => new()
    {
        ["sessionId"] = "parent-1",
        ["update"] = new JsonObject
        {
            ["sessionUpdate"] = "tool_call",
            ["toolCallId"] = toolCallId,
            ["title"] = "spawn_subagent",
            ["rawInput"] = new JsonObject
            {
                ["description"] = description,
                ["prompt"] = "子代理任务",
            },
            ["_meta"] = new JsonObject
            {
                ["x.ai/tool"] = new JsonObject { ["name"] = "spawn_subagent", ["kind"] = "task" },
            },
        },
    };

    private static JsonObject ChildFrame(string childSessionId, string kind, string text) => new()
    {
        ["sessionId"] = childSessionId,
        ["update"] = new JsonObject
        {
            ["sessionUpdate"] = kind,
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
        },
    };

    private static JsonObject ChildToolCall(string childSessionId, string toolCallId, string title, string status,
        string path) => new()
    {
        ["sessionId"] = childSessionId,
        ["update"] = new JsonObject
        {
            ["sessionUpdate"] = status == "completed" ? "tool_call_update" : "tool_call",
            ["toolCallId"] = toolCallId,
            ["title"] = title,
            ["kind"] = "read",
            ["status"] = status,
            ["rawInput"] = new JsonObject { ["target_file"] = path },
        },
    };
}
