using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Coax.Desktop.Services.Superagent;
using Coax.SuperAgent;
using Microsoft.Extensions.AI;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// 单测的回合传输：在测试进程里直接跑 <c>Coax.SuperAgent</c> 的真实会话循环
/// （<see cref="AgentRuntime"/>），模型客户端由调用方注入（通常指向本地假 Anthropic 端点）。
/// <para>
/// 这样断言仍然覆盖真实链路：MAF agent 循环、请求头、用量、压缩策略、会话状态序列化；
/// 只有「工具经能力通道执行」这一段需要能力通道，测试不提供时按无工具运行。
/// </para>
/// </summary>
internal static class SuperagentLoopBridge
{
    public static Func<string, JsonObject, CancellationToken, IAsyncEnumerable<JsonObject>> From(
        Func<SuperagentModel, SuperagentConversationContext, IChatClient> factory) =>
        (op, payload, ct) => RunAsync(new AgentRuntime(null, (model, context) => factory(model, context!)), op, payload, ct);

    private static async IAsyncEnumerable<JsonObject> RunAsync(AgentRuntime runtime, string op, JsonObject payload,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var channel = Channel.CreateUnbounded<JsonObject>();
        _ = Task.Run(async () =>
        {
            try
            {
                Task Emit(JsonObject frame)
                {
                    channel.Writer.TryWrite(frame);
                    return Task.CompletedTask;
                }
                if (op == "agent.compact")
                    await runtime.CompactAsync(payload, Emit, ct).ConfigureAwait(false);
                else
                    await runtime.TurnAsync(payload, Emit, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                channel.Writer.TryWrite(new JsonObject
                {
                    ["id"] = "",
                    ["ev"] = "error",
                    ["kind"] = ex.GetType().Name,
                    ["message"] = ex.Message,
                });
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        }, CancellationToken.None);

        await foreach (var frame in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            yield return frame;
    }
}
