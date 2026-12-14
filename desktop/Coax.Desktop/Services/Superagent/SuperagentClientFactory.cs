using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// 把模型目录的 <see cref="SuperagentModel"/> 装配成 MAF 可用的客户端 / agent。
/// 只引 <c>Microsoft.Agents.AI</c> 核心包；Messages 协议由 <see cref="AnthropicMessagesChatClient"/> 承担。
/// </summary>
public static class SuperagentClientFactory
{
    /// <summary>每次新建一份客户端（内部持有自己的 <see cref="System.Net.Http.HttpClient"/>，调用方负责 Dispose）。</summary>
    public static IChatClient CreateIChatClient(SuperagentModel model) => new AnthropicMessagesChatClient(model);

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
        var chatClient = CreateIChatClient(model);
        try
        {
            return chatClient.AsAIAgent(
                instructions: instructions,
                name: string.IsNullOrWhiteSpace(name) ? model.DisplayName : name,
                description: null,
                tools: tools?.ToList());
        }
        catch (Exception)
        {
            // 装配失败时把 HttpClient 一并释放，避免调用方拿不到实例却漏掉连接池。
            chatClient.Dispose();
            throw;
        }
    }
}
