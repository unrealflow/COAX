using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// 单测适配层：按历史工具名调用已登记命令，断言工具面与 <c>coax_do</c> 的同一实现。
/// 生产路径由能力通道直接分发（<see cref="SuperagentCapabilityServer"/>），这里只服务测试。
/// </summary>
internal static class SuperagentToolsTestSurface
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static Task<string> CreateSessionAsync(this SuperagentTools tools, string workspace, string task,
        string? todoId = null) =>
        Render(SuperagentTools.CreateSessionCoreAsync(tools.HostForTests, workspace, task, todoId));

    public static Task<string> CreateTodoAsync(this SuperagentTools tools, string workspace, string? title = null,
        string? body = null, string? acceptance = null, string? checksJson = null, int? order = null) =>
        Render(SuperagentTools.CreateTodoCoreAsync(tools.HostForTests, workspace, title, body, acceptance, checksJson, order));

    public static Task<string> CreateAutomationAsync(this SuperagentTools tools, string workspace, string name,
        string prompt, string scheduleKind, string? cron = null, bool enabled = true,
        IReadOnlyList<string>? channels = null, string? action = null, string? targetJobId = null,
        bool? targetEnabled = null, string? script = null, string? task = null, string? input = null,
        string? precheck = null) =>
        Render(SuperagentTools.CreateAutomationCoreAsync(tools.HostForTests, workspace, name, prompt, scheduleKind,
            cron, enabled, channels, action, targetJobId, targetEnabled,
            new SuperagentAutomationFields(script, task, input, precheck, null, null, null, null, null)));

    public static Task<string> ListAutomationsAsync(this SuperagentTools tools, string? workspace = null,
        bool? enabled = null, int limit = SuperagentTools.DefaultAutomationLimit) =>
        Render(SuperagentTools.ListAutomationsCoreAsync(tools.HostForTests, workspace, enabled, limit));

    public static Task<string> ListWorkspacesAsync(this SuperagentTools tools, CancellationToken ct = default) =>
        Command(tools, "workspace.list", new JsonObject(), ct);

    public static Task<string> ListRecentSessionsAsync(this SuperagentTools tools, string workspace,
        int limit = 5, CancellationToken ct = default) =>
        Command(tools, "session.list", new JsonObject { ["workspace"] = workspace, ["limit"] = limit }, ct);

    public static Task<string> ListTodosAsync(this SuperagentTools tools, string workspace, string status = "needs-you",
        int limit = 20, CancellationToken ct = default) =>
        Command(tools, "todo.list",
            new JsonObject { ["workspace"] = workspace, ["status"] = status, ["limit"] = limit }, ct);

    public static Task<string> SendMessageAsync(this SuperagentTools tools, string sessionId, string text,
        CancellationToken ct = default) =>
        Command(tools, "session.send", new JsonObject { ["sessionId"] = sessionId, ["text"] = text }, ct);

    public static Task<string> StopTurnAsync(this SuperagentTools tools, string sessionId,
        CancellationToken ct = default) =>
        Command(tools, "session.stop", new JsonObject { ["sessionId"] = sessionId }, ct);

    public static Task<string> CapabilitiesAsync(this SuperagentTools tools, string? domain = null,
        CancellationToken ct = default) => CapabilitiesAsync(tools, domain, autoTurn: false, ct);

    public static async Task<string> CapabilitiesAsync(this SuperagentTools tools, string? domain, bool autoTurn,
        CancellationToken ct = default)
    {
        var registry = tools.RegistryForTests ?? throw new InvalidOperationException("测试适配层需要注册表");
        var array = new JsonArray();
        foreach (var descriptor in registry.Describe(domain))
        {
            var paramArray = new JsonArray();
            foreach (var param in descriptor.Params)
            {
                paramArray.Add((JsonNode)new JsonObject
                {
                    ["name"] = param.Name,
                    ["kind"] = param.Kind,
                    ["required"] = param.Required,
                    ["description"] = param.Description,
                });
            }
            array.Add((JsonNode)new JsonObject
            {
                ["name"] = descriptor.Name,
                ["domain"] = descriptor.Domain,
                ["description"] = descriptor.Description,
                ["requiresApproval"] = descriptor.RequiresApproval || descriptor.Destructive,
                ["destructive"] = descriptor.Destructive,
                ["params"] = paramArray,
            });
        }
        await Task.CompletedTask.ConfigureAwait(false);
        return Render(SuperagentOutcome.Ok(new JsonObject
        {
            ["commands"] = array,
            ["search"] = tools.SearchAvailable ? "available" : "unavailable",
        }));
    }

    public static Task<string> DoAsync(this SuperagentTools tools, string name, JsonElement? parameters = null,
        CancellationToken ct = default)
    {
        var args = parameters is { ValueKind: JsonValueKind.Object }
            ? JsonNode.Parse(parameters.Value.GetRawText()) as JsonObject
            : null;
        return Command(tools, name, args, ct, tools.AutoTurn);
    }

    private static async Task<string> Command(SuperagentTools tools, string name, JsonObject? args,
        CancellationToken ct, bool autoTurn = false)
    {
        var registry = tools.RegistryForTests ?? throw new InvalidOperationException("测试适配层需要注册表");
        var result = await registry.ExecuteAsync(name, args, approved: false, ct, autoContinue: autoTurn)
            .ConfigureAwait(false);
        return result.ToJson().ToJsonString(Json);
    }

    private static Task<string> Render(Task<SuperagentOutcome> pending) => RenderAsync(pending);

    private static async Task<string> RenderAsync(Task<SuperagentOutcome> pending)
    {
        var outcome = await pending.ConfigureAwait(false);
        return Render(outcome);
    }

    private static string Render(SuperagentOutcome outcome)
    {
        var json = outcome.Error is null
            ? new JsonObject { ["ok"] = true, ["data"] = outcome.Data?.DeepClone() }
            : new JsonObject
            {
                ["ok"] = false,
                ["error"] = outcome.Error,
                ["message"] = outcome.Message,
            };
        return json.ToJsonString(Json);
    }
}
