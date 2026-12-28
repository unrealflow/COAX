using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// grok 原生 <c>ask_user_question</c> 接管回归：
/// <c>_x.ai/ask_user_question</c>（网关包裹）与 <c>x.ai/ask_user_question</c>（平铺）两种 wire 形态
/// 都要落到提问卡并回 <c>AskUserQuestionExtResponse</c>；无 handler 时回 <c>cancelled</c>（不是空对象，
/// 空对象会被 grok 判成 <c>missing field outcome</c>）；超时按 cancel 收尾且卡片标 Timed out。
/// </summary>
[Collection("hibernation-serial")]
public sealed class AskUserQuestionTakeoverTests
{
    [Fact]
    public async Task Wrapped_Request_Renders_Card_And_Returns_Accepted_Answers()
    {
        using var harness = new Harness();
        var task = ReverseAsync(harness.Session, "_x.ai/ask_user_question", WrappedPayload());

        var card = Assert.IsType<ElicitationCardRow>(
            harness.Runtime.Rows.OfType<ElicitationCardRow>().LastOrDefault());
        Assert.Equal("Form follow-up", card.HeaderTitle);
        Assert.Contains("Scope?", card.Message);

        var field = card.Fields[0];
        field.ChooseCommand.Execute(field.Options.First(o => o.Title == "UI"));
        card.SubmitCommand.Execute(null);

        var response = Assert.IsType<JsonObject>(await task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("accepted", Json.StrOf(response, "outcome"));
        var answers = Json.Obj(response["answers"])!;
        Assert.Equal("UI", Json.Str(answers["Scope?"]![0]));
        Assert.Equal("preview-ui",
            Json.StrOf(Json.Obj(Json.Obj(response["annotations"])!["Scope?"])!, "preview"));
        Assert.True(card.IsResolved);
    }

    [Fact]
    public async Task Flat_Request_Is_Taken_Over_Too()
    {
        using var harness = new Harness();
        var flat = (JsonObject)WrappedPayload()["params"]!.DeepClone();
        var task = ReverseAsync(harness.Session, "x.ai/ask_user_question", flat);

        var card = Assert.IsType<ElicitationCardRow>(
            harness.Runtime.Rows.OfType<ElicitationCardRow>().LastOrDefault());
        card.Fields[0].ChooseCommand.Execute(card.Fields[0].Options.First(o => o.Title == "Core"));
        card.SubmitCommand.Execute(null);

        var response = Assert.IsType<JsonObject>(await task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("accepted", Json.StrOf(response, "outcome"));
        Assert.Equal("Core", Json.Str(Json.Obj(response["answers"])!["Scope?"]![0]));
    }

    [Fact]
    public async Task Timeout_Resolves_Card_As_Cancelled()
    {
        using var harness = new Harness();
        Environment.SetEnvironmentVariable("COAX_ASK_TIMEOUT_MS", "80");
        try
        {
            var task = ReverseAsync(harness.Session, "_x.ai/ask_user_question", WrappedPayload());
            var card = Assert.IsType<ElicitationCardRow>(
                harness.Runtime.Rows.OfType<ElicitationCardRow>().LastOrDefault());

            var response = Assert.IsType<JsonObject>(await task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal("cancelled", Json.StrOf(response, "outcome"));
            Assert.True(card.IsResolved);
            Assert.Equal("Timed out", card.ResolvedText);
        }
        finally
        {
            Environment.SetEnvironmentVariable("COAX_ASK_TIMEOUT_MS", null);
        }
    }

    [Fact]
    public async Task Missing_Handler_Returns_Cancelled_Not_Empty_Object()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-ask-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var session = new GrokSession(new GrokSessionOptions { Cwd = dir });
            var response = Assert.IsType<JsonObject>(
                await ReverseAsync(session, "_x.ai/ask_user_question", WrappedPayload()).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal("cancelled", Json.StrOf(response, "outcome"));
            Assert.Single(response);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { /* 临时目录 */ }
        }
    }

    private static JsonObject WrappedPayload() => new()
    {
        ["method"] = "x.ai/ask_user_question",
        ["params"] = new JsonObject
        {
            ["sessionId"] = "ask",
            ["toolCallId"] = "tc-ask-1",
            ["mode"] = "default",
            ["questions"] = new JsonArray(
                new JsonObject
                {
                    ["question"] = "Scope?",
                    ["options"] = new JsonArray(
                        new JsonObject { ["label"] = "UI", ["description"] = "render only", ["preview"] = "preview-ui" },
                        new JsonObject { ["label"] = "Core", ["description"] = "session and bridge" }),
                }),
        },
    };

    private static Task<object?> ReverseAsync(GrokSession session, string method, JsonObject p) =>
        (Task<object?>)typeof(GrokSession)
            .GetMethod("HandleReverseRequestAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(session, [method, p])!;

    private sealed class Harness : IDisposable
    {
        private readonly string _dir;

        public Harness()
        {
            _dir = Path.Combine(Path.GetTempPath(), "coax-ask-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            Vm = new MainWindowViewModel(cwd: _dir, ui: new SynchronousUiDispatcher(), scheduler: new ManualUiScheduler());
            Runtime = new SessionRuntime(new SynchronousUiDispatcher())
            {
                LocalId = "ask",
                Workspace = Vm.State,
                Session = new GrokSession(new GrokSessionOptions { Cwd = _dir }),
            };
            Runtime.SetSessionId("ask");
            Vm.RegisterRuntime(Vm.State, Runtime);
            // 生产路径在 SessionController 建会话时接线；测试直接走同一入口。
            Vm.HookSession(Runtime);
            Vm.ActivateSession(Runtime);
        }

        public MainWindowViewModel Vm { get; }

        public SessionRuntime Runtime { get; }

        public GrokSession Session => Runtime.Session!;

        public void Dispose()
        {
            Vm.DetachSharedEvents();
            try { Directory.Delete(_dir, true); } catch (Exception) { /* 临时目录 */ }
        }
    }
}
