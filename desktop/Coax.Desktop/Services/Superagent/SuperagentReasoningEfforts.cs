using System;
using System.Collections.Generic;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Coax.Desktop.Services.Superagent;

/// <summary>Super agent 的一个推理强度档位；BudgetTokens 与 <see cref="AnthropicMessagesChatClient"/> 的 thinking 映射一致。</summary>
public sealed record SuperagentReasoningEffort(string Id, string Label, ReasoningEffort Effort, int BudgetTokens);

/// <summary>
/// Super agent 的推理强度档位表（<c>agents.json</c> 的 <c>superagent.reasoningEffort</c> 只认这里的 id）。
/// <para>
/// Super 走 Anthropic Messages，档位对应 thinking budget；ACP 会话的 <c>reasoning_effort</c> 取值域
/// 由服务端 configOptions 决定，两边不共用取值域。
/// </para>
/// </summary>
public static class SuperagentReasoningEfforts
{
    public const string DefaultId = "high";

    /// <summary>没有显式上限时与 <see cref="AnthropicMessagesChatClient"/> 的默认值一致。</summary>
    private const int DefaultMaxTokens = 8192;

    /// <summary>thinking 之外留给正文 / 工具调用的输出余量。</summary>
    private const int OutputHeadroomTokens = 4096;

    public static IReadOnlyList<SuperagentReasoningEffort> All { get; } =
    [
        new("low", "Low", ReasoningEffort.Low, 2048),
        new("medium", "Medium", ReasoningEffort.Medium, 8192),
        new("high", "High", ReasoningEffort.High, 16384),
    ];

    public static SuperagentReasoningEffort Default => All[^1];

    /// <summary>按 id 查找；未知 / 空值回落到默认档（配置写坏不影响发消息）。</summary>
    public static SuperagentReasoningEffort FromId(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            foreach (var effort in All)
            {
                if (string.Equals(effort.Id, id.Trim(), StringComparison.OrdinalIgnoreCase)) return effort;
            }
        }
        return Default;
    }

    public static string NormalizeId(string? id) => FromId(id).Id;

    /// <summary>
    /// 每轮传给 MAF 的运行选项：Reasoning 走 thinking，MaxOutputTokens 保证 budget 之外还有正文余量。
    /// 模型配置了更大的 <c>max_completion_tokens</c> 时沿用配置值。
    /// </summary>
    public static ChatClientAgentRunOptions CreateRunOptions(string? id, int? configuredMaxOutputTokens)
    {
        var effort = FromId(id);
        var configured = configuredMaxOutputTokens is int value && value > 0 ? value : DefaultMaxTokens;
        var maxTokens = Math.Max(configured, effort.BudgetTokens + OutputHeadroomTokens);
        return new ChatClientAgentRunOptions(new ChatOptions
        {
            Reasoning = new ReasoningOptions { Effort = effort.Effort },
            MaxOutputTokens = maxTokens,
        });
    }
}
