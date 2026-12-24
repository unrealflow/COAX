using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;
using Coax.Acp;
using Coax.Desktop.Controls;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 显示层非 ASCII 不转义，以及 live 分段模型（ChatACP streamSeg 口径）：
/// 段内 thought / assistant 交错续写同一行，只在可见边界切段。
/// </summary>
public sealed class TranscriptSegmentTests
{
    [Fact]
    public void JsonTree_Multiline_Chinese_Is_Not_Unicode_Escaped()
    {
        var json = "{\"command\":\"测试\\n第二行\"}";
        Assert.True(JsonTree.TryBuildLines(json, out var lines));

        var rendered = string.Join("\n", lines.Select(line => string.Concat(line.Select(seg => seg.Text))));
        Assert.Contains("测试", rendered, StringComparison.Ordinal);
        Assert.Contains("第二行", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u", rendered, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Display_Json_Keeps_NonAscii_For_Tool_Input()
    {
        var update = GrokUpdate.Parse(new JsonObject
        {
            ["sessionId"] = "s1",
            ["update"] = new JsonObject
            {
                ["sessionUpdate"] = "tool_call",
                ["toolCallId"] = "t1",
                ["title"] = "run",
                ["rawInput"] = new JsonObject { ["description"] = "查看提交" },
            },
        });

        Assert.NotNull(update.ToolCall);
        Assert.Contains("查看提交", update.ToolCall!.InputJson!, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u67e5", update.ToolCall.InputJson!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Thought_Answer_Thought_In_One_Segment_Stays_One_Thought_And_One_Assistant()
    {
        using var fx = new VmFixture();
        fx.Push(Thought("先想"));
        fx.Push(Assistant("答案"));
        fx.Push(Thought("再想"));
        fx.Push(Assistant("续答"));

        var thoughts = fx.Runtime.Rows.OfType<ThoughtRow>().ToList();
        var assistants = fx.Runtime.Rows.OfType<AssistantRow>().ToList();
        Assert.Single(thoughts);
        Assert.Equal("先想再想", thoughts[0].Text);
        Assert.Single(assistants);
        Assert.Equal("答案续答", assistants[0].Text);
        // thought 排在正文之前，正文气泡保持在同一行对象上。
        Assert.True(fx.Runtime.Rows.IndexOf(thoughts[0]) < fx.Runtime.Rows.IndexOf(assistants[0]));
        Assert.Single(fx.Runtime.DisplayRows.OfType<ThoughtRow>());
        Assert.Single(fx.Runtime.DisplayRows.OfType<AssistantRow>());
    }

    [Fact]
    public void Whitespace_First_Thought_Does_Not_Create_Row()
    {
        using var fx = new VmFixture();
        fx.Push(Thought("\n\n"));
        Assert.Empty(fx.Runtime.Rows);
        Assert.Null(fx.Runtime.ThoughtRow);

        fx.Push(Thought("真正思考"));
        var thought = Assert.IsType<ThoughtRow>(Assert.Single(fx.Runtime.Rows));
        Assert.Equal("真正思考", thought.Text);
    }

    [Fact]
    public void Tool_And_Plan_Are_Segment_Boundaries_And_Patch_Is_Not()
    {
        using var fx = new VmFixture();
        fx.Push(Thought("段一思考"));
        fx.Push(Assistant("段一答案"));
        fx.Push(ToolCall("call-1", "Run", isUpdate: false));
        fx.Push(Thought("段二思考"));
        fx.Push(Assistant("段二答案"));
        // 对已有工具行的 patch 不切段：段二续写同一行。
        fx.Push(ToolCall("call-1", "Run", isUpdate: true));
        fx.Push(Thought("续"));
        fx.Push(Assistant("续"));
        // 计划更新是边界：开段三。
        fx.Push(Plan("步骤"));
        fx.Push(Thought("段三思考"));
        fx.Push(Assistant("段三答案"));

        var thoughts = fx.Runtime.Rows.OfType<ThoughtRow>().Select(t => t.Text).ToList();
        var assistants = fx.Runtime.Rows.OfType<AssistantRow>().Select(a => a.Text).ToList();
        Assert.Equal(["段一思考", "段二思考续", "段三思考"], thoughts);
        Assert.Equal(["段一答案", "段二答案续", "段三答案"], assistants);
    }

    [Fact]
    public void User_Message_Is_Segment_Boundary_And_Finalizes_Both_Rows()
    {
        using var fx = new VmFixture();
        fx.Push(Thought("第一段思考"));
        fx.Push(Assistant("第一段答案"));
        fx.Push(User("下一问"));
        fx.Push(Thought("第二段思考"));
        fx.Push(Assistant("第二段答案"));

        Assert.Equal(2, fx.Runtime.Rows.OfType<ThoughtRow>().Count());
        Assert.Equal(["第一段答案", "第二段答案"],
            fx.Runtime.Rows.OfType<AssistantRow>().Select(a => a.Text).ToList());
        var firstThought = fx.Runtime.Rows.OfType<ThoughtRow>().First();
        Assert.False(firstThought.IsRunning);
    }

    [Fact]
    public void CloseSegment_Finalizes_Thought_And_Assistant()
    {
        using var fx = new VmFixture();
        fx.Push(Thought("思考"));
        fx.Push(Assistant("答案"));
        Assert.NotNull(fx.Runtime.ThoughtRow);
        Assert.NotNull(fx.Runtime.AssistantRow);

        fx.Vm.SessionHost.CloseSegment(fx.Runtime);

        Assert.Null(fx.Runtime.ThoughtRow);
        Assert.Null(fx.Runtime.AssistantRow);
        var thought = Assert.Single(fx.Runtime.Rows.OfType<ThoughtRow>());
        Assert.False(thought.IsRunning);
    }

    [Fact]
    public void Foreign_Session_Update_Is_Rejected_By_View_Model()
    {
        using var fx = new VmFixture();
        fx.Runtime.SetSessionId("parent");
        fx.Push(Thought("子会话思考", "child"));
        fx.Push(Assistant("子会话正文", "child"));
        Assert.Empty(fx.Runtime.Rows);

        fx.Push(Thought("父会话思考", "parent"));
        Assert.Single(fx.Runtime.Rows);
    }

    [Fact]
    public async Task ReplayTranscript_Adopts_Archive_Session_So_History_Is_Not_Filtered_Out()
    {
        // 历史载入复用当前 agent 连接：运行时还挂着上一会话的 id，档案行带的是目标会话 id。
        // 磁盘回放必须按档案会话登记身份，否则 Apply 的会话过滤丢掉整段历史，载入后只剩空态。
        using var fx = new VmFixture();
        fx.Runtime.SetSessionId("previous-session");

        var home = Path.Combine(Path.GetTempPath(), "coax-replay-" + Guid.NewGuid().ToString("N"));
        var sessionId = Guid.NewGuid().ToString();
        var dir = Path.Combine(home, ".grok", "sessions", GrokSessionDisk.GrokEncodeDirName(fx.Vm.Cwd), sessionId);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "summary.json"), new JsonObject
        {
            ["info"] = new JsonObject { ["id"] = sessionId, ["cwd"] = fx.Vm.Cwd },
            ["session_summary"] = "replay-test",
            ["updated_at"] = "2026-12-24T00:00:00Z",
            ["num_chat_messages"] = 1,
        }.ToJsonString());
        File.WriteAllText(Path.Combine(dir, "updates.jsonl"),
            new JsonObject
            {
                ["timestamp"] = 1,
                ["method"] = "session/update",
                ["params"] = new JsonObject
                {
                    ["sessionId"] = sessionId,
                    ["update"] = new JsonObject
                    {
                        ["sessionUpdate"] = "agent_message_chunk",
                        ["content"] = new JsonObject { ["type"] = "text", ["text"] = "历史正文" },
                    },
                },
            }.ToJsonString() + "\n");

        var previousHome = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = home;
        try
        {
            fx.Runtime.Transcript = GrokTranscriptLog.Open(sessionId, fx.Vm.Cwd);
            Assert.NotNull(fx.Runtime.Transcript);
            fx.Runtime.Controller = new SessionController(fx.Runtime,
                new SessionHostAdapter(fx.Vm), new SynchronousUiDispatcher());

            var result = await fx.Runtime.Controller.ReplayTranscriptAsync();

            Assert.Equal(TranscriptReplayStatus.Restored, result.Status);
            Assert.Contains(fx.Runtime.Rows.OfType<AssistantRow>(), row => row.Text.Contains("历史正文"));
            // 临时身份只属于本次回放：结束复位，不留给后续 session/load 与去重判断。
            Assert.Equal("", fx.Runtime.LoadingSessionId);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previousHome;
            try { Directory.Delete(home, recursive: true); } catch (Exception) { /* 测试清理 */ }
        }
    }

    // ───────────────────────────── 夹具 ─────────────────────────────

    private sealed class VmFixture : IDisposable
    {
        private readonly string _dir;
        private readonly GrokSession _session;
        public MainWindowViewModel Vm { get; }
        public SessionRuntime Runtime { get; }

        public VmFixture()
        {
            _dir = Path.Combine(Path.GetTempPath(), "coax-seg-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            Vm = new MainWindowViewModel(cwd: _dir, ui: new SynchronousUiDispatcher(), scheduler: new ManualUiScheduler());
            _session = new GrokSession(new GrokSessionOptions { Cwd = _dir });
            Runtime = new SessionRuntime(new SynchronousUiDispatcher())
            {
                LocalId = "seg-1",
                Session = _session,
            };
            Vm.RegisterRuntime(Vm.State, Runtime);
        }

        public void Push(GrokUpdate update)
        {
            Vm.ApplyUpdate(Runtime, update);
            // 控制器的时间片 flush 每次排空后都会把流式缓冲写回 Text（G4）；这里同步模拟。
            (Runtime.AssistantRow as IStreamingRow)?.FlushStreaming();
            (Runtime.ThoughtRow as IStreamingRow)?.FlushStreaming();
        }

        public void Dispose()
        {
            Vm.DetachSharedEvents();
            try { _session.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* 已停 */ }
            try { Directory.Delete(_dir, true); } catch { /* 临时目录 */ }
        }
    }

    private static GrokUpdate TextUpdate(string kind, string sessionId, string text) => GrokUpdate.Parse(new JsonObject
    {
        ["sessionId"] = sessionId,
        ["update"] = new JsonObject
        {
            ["sessionUpdate"] = kind,
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
        },
    });

    private static GrokUpdate Thought(string text, string sessionId = "seg-1") =>
        TextUpdate("agent_thought_chunk", sessionId, text);

    private static GrokUpdate Assistant(string text, string sessionId = "seg-1") =>
        TextUpdate("agent_message_chunk", sessionId, text);

    private static GrokUpdate User(string text, string sessionId = "seg-1") =>
        TextUpdate("user_message_chunk", sessionId, text);

    private static GrokUpdate ToolCall(string id, string title, bool isUpdate, string sessionId = "seg-1") =>
        GrokUpdate.Parse(new JsonObject
        {
            ["sessionId"] = sessionId,
            ["update"] = new JsonObject
            {
                ["sessionUpdate"] = isUpdate ? "tool_call_update" : "tool_call",
                ["toolCallId"] = id,
                ["title"] = title,
                ["status"] = isUpdate ? "completed" : "in_progress",
                ["rawInput"] = new JsonObject { ["command"] = "echo hi" },
            },
        });

    private static GrokUpdate Plan(string content, string sessionId = "seg-1") =>
        GrokUpdate.Parse(new JsonObject
        {
            ["sessionId"] = sessionId,
            ["update"] = new JsonObject
            {
                ["sessionUpdate"] = "plan",
                ["entries"] = new JsonArray(
                    new JsonObject { ["content"] = content, ["status"] = "pending", ["priority"] = "medium" }),
            },
        });
}
