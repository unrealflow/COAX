using System;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// 把模型目录的 <see cref="SuperagentModel"/> 装配成 MAF 可用的客户端 / agent。
/// <para>
/// Super agent 的模型层只在独立进程（<c>Coax.SuperAgent.exe</c>）里运行：桌面进程不持有进程内模型客户端。
/// 可执行文件缺失时直接抛 <see cref="SuperagentHostException"/>（<see cref="SuperagentHostFailureKind.ExeMissing"/>），
/// 由会话把原因显示成明确的不可用状态，不静默降级成「功能消失」。
/// </para>
/// </summary>
public static class SuperagentClientFactory
{
    /// <summary>
    /// 新建 IPC 客户端：进程外（首次调用才拉起子进程）。独立进程不可用时抛出分类错误，
    /// 不返回任何进程内实现。
    /// </summary>
    public static IChatClient CreateIChatClient(SuperagentModel model, Action<string>? log = null,
        SuperagentConversationContext? context = null)
    {
        if (!SuperagentHostProcess.Available)
            throw new SuperagentHostException(SuperagentHostFailureKind.ExeMissing,
                "Super agent 必须通过独立进程运行：未找到 Coax.SuperAgent.exe（应用目录 / 开发产物 / COAX_SUPERAGENT_EXE）");
        return new SuperagentIpcChatClient(model, context, log);
    }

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
            // 装配失败时释放客户端；IPC 客户端不持有共享连接。
            if (chatClient is null) client.Dispose();
            throw;
        }
    }
}
