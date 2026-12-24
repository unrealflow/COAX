using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ChatACP.WorkerServer.Core.Acp;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 历史会话载入回归：会话运行时已有旧 SessionId 时，在已启动的连接上换会话
/// （SessionController.LoadAsync）必须先用 LoadingSessionId 建立目标身份，再回放 updates.jsonl；
/// 否则档案回放行会被视图模型的按会话路由按旧会话 id 整批丢弃，界面只剩空态。
/// </summary>
[Collection("hibernation-serial")]
public sealed class TranscriptLoadSessionTests
{
    private const string OldSessionId = "old-session";
    private const string TargetSessionId = "target-session";

    [Fact]
    public async Task LoadAsync_Shows_Transcript_When_Runtime_Already_Has_Old_SessionId()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-load-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        MainWindowViewModel? vm = null;
        GrokSession? session = null;
        try
        {
            var ui = new SynchronousUiDispatcher();
            var workScheduler = new UiWorkScheduler(ui);
            vm = new MainWindowViewModel(cwd: dir, ui: ui, scheduler: new ManualUiScheduler());
            var home = Path.Combine(dir, "home");
            WriteTranscriptFixture(home, vm.Cwd, TargetSessionId,
                "历史正文-第一段", "历史正文-第二段");
            var previousHome = GrokSessionDisk.HomeOverride;
            GrokSessionDisk.HomeOverride = home;
            try
            {
                var duplex = new FakeDuplex
                {
                    Responder = req => Response(req),
                };
                session = CreateWiredSession(vm.Cwd, duplex, OldSessionId);
                await duplex.ReadLoopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

                var runtime = new SessionRuntime(ui)
                {
                    LocalId = "session-1",
                    Session = session,
                    SessionId = OldSessionId,
                };
                vm.RegisterRuntime(vm.State, runtime);
                runtime.Controller = new SessionController(runtime, vm.SessionHost, ui, workScheduler);

                await runtime.Controller.LoadAsync(TargetSessionId, "历史会话", replay: true)
                    .WaitAsync(TimeSpan.FromSeconds(10));

                Assert.DoesNotContain(runtime.Rows, row => row is ErrorRow);
                Assert.Equal(TargetSessionId, runtime.SessionId);
                Assert.Equal("", runtime.LoadingSessionId);
                Assert.False(runtime.Replaying);
                Assert.False(runtime.SuppressReplay);
                Assert.Contains(runtime.Rows.OfType<AssistantRow>(),
                    row => row.Text.Contains("历史正文", StringComparison.Ordinal));
                Assert.False(vm.IsTranscriptEmpty);
                Assert.NotEmpty(vm.DisplayRows);
            }
            finally
            {
                GrokSessionDisk.HomeOverride = previousHome;
            }
        }
        finally
        {
            if (session is not null)
            {
                try { await session.DisposeAsync(); } catch (Exception) { /* 已停 */ }
            }
            vm?.DetachSharedEvents();
            try { Directory.Delete(dir, true); } catch (Exception) { /* 临时目录 */ }
        }
    }

    [Fact]
    public async Task Loading_Session_Routes_Only_Target_Or_Live_Id_And_Keeps_Old_Reachable_After_Clear()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-load-route-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        MainWindowViewModel? vm = null;
        GrokSession? session = null;
        try
        {
            var ui = new SynchronousUiDispatcher();
            vm = new MainWindowViewModel(cwd: dir, ui: ui, scheduler: new ManualUiScheduler());
            session = new GrokSession(new GrokSessionOptions { Cwd = dir });
            var runtime = new SessionRuntime(ui)
            {
                LocalId = "route-1",
                Session = session,
                SessionId = OldSessionId,
                LoadingSessionId = TargetSessionId,
                Replaying = true,
            };
            vm.RegisterRuntime(vm.State, runtime);

            // 载入在飞：旧会话的迟到更新不得混进正在重建的新会话流。
            vm.ApplyUpdate(runtime, AssistantUpdate("旧会话迟到更新", OldSessionId));
            Assert.Empty(runtime.Rows);

            // 目标会话的档案回放（以及 agent 回传的新 id）必须放行。
            vm.ApplyUpdate(runtime, AssistantUpdate("目标会话历史", TargetSessionId));
            Assert.Single(runtime.Rows);
            Assert.Equal("目标会话历史", ((AssistantRow)runtime.Rows[0]).Text);

            // 载入收尾撤掉临时键后，旧会话 id 重新可达（例如载入失败、连接仍停在旧会话）。
            runtime.LoadingSessionId = "";
            vm.ApplyUpdate(runtime, AssistantUpdate("旧会话恢复", OldSessionId));
            (runtime.AssistantRow as IStreamingRow)?.FlushStreaming();
            Assert.Single(runtime.Rows);
            Assert.Equal("目标会话历史旧会话恢复", ((AssistantRow)runtime.Rows[0]).Text);
        }
        finally
        {
            if (session is not null)
            {
                try { await session.DisposeAsync(); } catch (Exception) { /* 已停 */ }
            }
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

    private static void WriteTranscriptFixture(string home, string cwd, string sessionId, params string[] assistantTexts)
    {
        var sessionDir = Path.Combine(home, ".grok", "sessions",
            GrokSessionDisk.GrokEncodeDirName(cwd), sessionId);
        Directory.CreateDirectory(sessionDir);
        File.WriteAllText(Path.Combine(sessionDir, "summary.json"), new JsonObject
        {
            ["info"] = new JsonObject { ["id"] = sessionId, ["cwd"] = cwd },
            ["session_summary"] = "load-session-test",
            ["updated_at"] = "2026-12-24T00:00:00Z",
            ["num_chat_messages"] = assistantTexts.Length,
        }.ToJsonString());
        var sb = new StringBuilder();
        foreach (var text in assistantTexts)
        {
            sb.Append(new JsonObject
            {
                ["timestamp"] = 1,
                ["method"] = "session/update",
                ["params"] = new JsonObject
                {
                    ["sessionId"] = sessionId,
                    ["update"] = new JsonObject
                    {
                        ["sessionUpdate"] = "agent_message_chunk",
                        ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
                    },
                },
            }.ToJsonString()).Append('\n');
        }
        File.WriteAllText(Path.Combine(sessionDir, "updates.jsonl"), sb.ToString(), new UTF8Encoding(false));
    }

    private static JsonObject? Response(JsonObject req)
    {
        var method = req["method"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
        JsonObject result = method switch
        {
            "initialize" => new JsonObject
            {
                ["protocolVersion"] = 1,
                ["agentCapabilities"] = new JsonObject { ["loadSession"] = true },
                ["_meta"] = new JsonObject { ["agentVersion"] = "load-test" },
            },
            "session/load" => new JsonObject { ["sessionId"] = TargetSessionId },
            "_x.ai/session/info" => new JsonObject
            {
                ["context"] = new JsonObject { ["total"] = 250_000, ["used"] = 1 },
            },
            _ => new JsonObject(),
        };
        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = req["id"]!.DeepClone(),
            ["result"] = result,
        };
    }

    private static GrokSession CreateWiredSession(string cwd, FakeDuplex duplex, string sessionId)
    {
        var session = new GrokSession(new GrokSessionOptions
        {
            Cwd = cwd,
            LeaderEnabled = false,
            FsBridgeEnabled = false,
            TerminalBridgeEnabled = false,
        });
        var acp = new AcpClient { HoldOnDuplexClose = true };
        acp.AttachDuplex(duplex);
        var connection = typeof(GrokSession)
            .GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(session)!;
        connection.GetType().GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(connection, acp);
        connection.GetType().GetMethod("WireClient", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(connection, [acp]);
        typeof(GrokSession)
            .GetProperty(nameof(GrokSession.SessionId), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(session, sessionId);
        return session;
    }

    private sealed class FakeDuplex : IAcpDuplex
    {
        private readonly object _gate = new();
        private readonly List<JsonObject> _pendingBeforeLoop = [];
        private Action<string>? _onLine;

        public TaskCompletionSource ReadLoopStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<JsonObject, JsonObject?>? Responder { get; set; }

        public Task SendLineAsync(string line, CancellationToken ct = default)
        {
            var msg = JsonNode.Parse(line) as JsonObject;
            if (msg is null) return Task.CompletedTask;
            if (msg["id"] is not null && msg["method"] is not null)
            {
                var response = Responder?.Invoke(msg);
                if (response is not null) Push(response);
            }
            return Task.CompletedTask;
        }

        public async Task RunReadLoopAsync(Action<string> onLine, CancellationToken ct)
        {
            List<JsonObject> backlog;
            lock (_gate)
            {
                _onLine = onLine;
                backlog = [.. _pendingBeforeLoop];
                _pendingBeforeLoop.Clear();
            }
            ReadLoopStarted.TrySetResult();
            foreach (var message in backlog) onLine(message.ToJsonString());
            try { await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { /* 测试结束关闭 */ }
        }

        public Task CloseAsync() => Task.CompletedTask;

        private void Push(JsonObject message)
        {
            Action<string>? onLine;
            lock (_gate)
            {
                onLine = _onLine;
                if (onLine is null) _pendingBeforeLoop.Add(message);
            }
            onLine?.Invoke(message.ToJsonString());
        }
    }
}
