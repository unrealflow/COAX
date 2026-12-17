using System.Collections.Generic;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 上下文用量分母（ChatACP 0.24.6 WIP <c>contextWindow.ts</c> 对齐）：
/// agent 上报窗口 → 配置值 → 缺省 250000，以及模型元数据的解析口径。
/// </summary>
public sealed class ContextWindowTests
{
    [Fact]
    public void ResolveWindow_PrefersReportedThenConfiguredThenDefault()
    {
        // agent 上报（session/new 模型元数据 或 x.ai/session/info）优先。
        Assert.Equal(500_000, ContextBudget.ResolveWindow(null, 500_000));
        Assert.Equal(500_000, ContextBudget.ResolveWindow(250_000, 500_000));
        // 未上报：回落配置项，再回落缺省。
        Assert.Equal(128_000, ContextBudget.ResolveWindow(128_000, null));
        Assert.Equal(ContextBudget.DefaultContextWindowTokens, ContextBudget.ResolveWindow(null, null));
        // 非正值一律视为未设置（ChatACP 同样四舍五入后非正回落）。
        Assert.Equal(ContextBudget.DefaultContextWindowTokens, ContextBudget.ResolveWindow(0, 0));
        Assert.Equal(128_000, ContextBudget.ResolveWindow(128_000, -1));
    }

    [Fact]
    public void ModelWindow_TakesMaxContextWindowsThenTotalTokens()
    {
        // Grok 的模型元数据：可选的多个窗口取最大（override 档位），其次 totalContextTokens。
        Assert.Equal(2_000_000, ContextBudget.ModelWindow([128_000, 2_000_000], 500_000));
        Assert.Equal(200_000, ContextBudget.ModelWindow([], 200_000));
        Assert.Null(ContextBudget.ModelWindow([], null));
        Assert.Null(ContextBudget.ModelWindow([0], 0));
        Assert.Null(ContextBudget.ModelWindow(null, null));
    }

    [Fact]
    public void Percent_UsesReportedWindowForDonut()
    {
        // 分子不变、分母换成 agent 上报值：50k 在 2M 窗口里是 3%，在缺省 250k 里是 20%。
        var reported = ContextBudget.ResolveWindow(null, 2_000_000);
        Assert.Equal(3, ContextBudget.Percent(50_000, reported));
        Assert.Equal(20, ContextBudget.Percent(50_000, ContextBudget.DefaultContextWindowTokens));
    }

    [Fact]
    public void Title_ShowsReportedCeiling()
    {
        var usage = new ContextUsage(null, 40_000, null, 50_000, null, null, null);
        var title = ContextBudget.Title(usage, ContextBudget.ResolveWindow(null, 500_000));
        Assert.Contains("500,000", title);
        Assert.Contains("50,000", title);
        Assert.Contains("10%", title);
    }

    [Fact]
    public void ContextTokens_Reads_The_Last_Prompt_And_Ignores_Output()
    {
        // 一次调用 prompt=20,000 / output=1,000：上下文 20,000，不是 21,000。
        var single = new ContextUsage("m", 20_000, 1_000, 20_000, null, null, null);
        Assert.Equal(20_000, ContextBudget.ContextTokens(single));

        // 同一回合 5 次调用各 20k：成本输入 100,000，上下文仍是最后一次的 20,000。
        var loop = new ContextUsage("m", 100_000, 5_000, 20_000, null, null, null);
        Assert.Equal(20_000, ContextBudget.ContextTokens(loop));

        // TotalTokens 缺失才退回 InputTokens（ACP 旧字段形态）；都没有时为 null。
        var noTotal = new ContextUsage("m", 20_000, 1_000, null, null, null, null);
        Assert.Equal(20_000, ContextBudget.ContextTokens(noTotal));
        Assert.Null(ContextBudget.ContextTokens(null));
    }
}
