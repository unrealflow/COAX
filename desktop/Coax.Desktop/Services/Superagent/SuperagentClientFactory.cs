using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// 把模型目录的 <see cref="SuperagentModel"/> 装配成 MAF 可用的客户端 / agent。
/// 只引 <c>Microsoft.Agents.AI</c> 核心包；Messages 协议由 <see cref="AnthropicMessagesChatClient"/> 承担。
/// </summary>
public static class SuperagentClientFactory
{
    /// <summary>
    /// 共享连接池：所有 Super-agent 客户端复用一份 <see cref="System.Net.Http.HttpClient"/>（10 分钟超时）。
    /// 客户端不拥有它，<c>Dispose</c> 不会释放；需要隔离连接池时走注入构造。
    /// </summary>
    private static readonly System.Net.Http.HttpClient SharedHttp = new()
    {
        Timeout = TimeSpan.FromMinutes(10),
    };

    /// <summary>新建客户端，默认复用 <see cref="SharedHttp"/>。</summary>
    public static IChatClient CreateIChatClient(SuperagentModel model, Action<string>? log = null,
        SuperagentConversationContext? context = null) =>
        new AnthropicMessagesChatClient(model, SharedHttp, log, context);

    /// <summary>
    /// 创建一个单轮 agent：模型 id 走客户端默认值，工具走 <c>ChatOptions.Tools</c>。
    /// MAF 会在客户端外层补 <c>FunctionInvokingChatClient</c>，function call / result 自动闭环。
    /// </summary>
    public static AIAgent CreateAgent(
        SuperagentModel model,
        IEnumerable<AITool>? tools = null,
        string? name = null,
        string? instructions = null)
    {
        return CreateAgent(model, new ChatClientAgentOptions
        {
            Name = string.IsNullOrWhiteSpace(name) ? model.DisplayName : name,
            ChatOptions = new ChatOptions
            {
                Instructions = instructions,
                Tools = tools?.ToList(),
            },
        });
    }

    /// <summary>
    /// 用 <see cref="ChatClientAgentOptions"/> 装配 agent：tools / instructions（<c>ChatOptions</c>）、
    /// <c>AIContextProviders</c> 与 <c>UseProvidedChatClientAsIs</c> 都由调用方显式给出。
    /// </summary>
    public static AIAgent CreateAgent(SuperagentModel model, ChatClientAgentOptions options,
        IChatClient? chatClient = null)
    {
        var client = chatClient ?? CreateIChatClient(model);
        try
        {
            return client.AsAIAgent(options);
        }
        catch (Exception)
        {
            // 装配失败时释放客户端；默认走共享 HttpClient，不会被一并释放。
            if (chatClient is null) client.Dispose();
            throw;
        }
    }
}
