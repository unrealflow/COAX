using System.Text.Json.Nodes;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 输入栏上下文用量 hover 面板：字段顺序 / 缺失字段 / 数值来源与 ChatACP ContextDonut 对齐。
/// </summary>
public sealed class ContextUsagePanelTests
{
    private static JsonObject Meta(string usageJson) => new()
    {
        ["_meta"] = JsonNode.Parse(usageJson),
    };

    [Fact]
    public void Snapshot_Matches_ChatAcp_Popover_Fields_And_Formats()
    {
        var usage = ContextBudget.FromPromptResult(Meta("""
        {
          "modelId": "deepseek-v4.1-flash",
          "inputTokens": 115102,
          "outputTokens": 798,
          "totalTokens": 150888,
          "cachedReadTokens": 112433,
          "reasoningTokens": 190,
          "usage": {
            "inputTokens": 633965,
            "outputTokens": 5121,
            "totalTokens": 639086,
            "cachedReadTokens": 609000,
            "modelCalls": 6,
            "apiDurationMs": 72000,
            "numTurns": 6,
            "modelUsage": {
              "deepseek-v4.1-flash": {
                "inputTokens": 633965,
                "outputTokens": 5121,
                "totalTokens": 639086,
                "modelCalls": 6,
                "apiDurationMs": 72000
              }
            }
          }
        }
        """));

        Assert.NotNull(usage);
        var snapshot = ContextUsagePanel.Build(usage, 262144);
        Assert.Equal("Context 用量 · 150,888 / 262,144 (58%)", snapshot.Title);
        Assert.True(snapshot.ShowModel);
        Assert.Equal("deepseek-v4.1-flash", snapshot.ModelText);
        Assert.Equal("97.7%", snapshot.TurnCacheText);
        Assert.Equal("115,102（缓存读取 112,433）", snapshot.TurnInputText);
        Assert.Equal("798", snapshot.TurnOutputText);
        Assert.Equal("190", snapshot.TurnReasoningText);
        Assert.True(snapshot.HasSession);
        Assert.Equal("96.1%", snapshot.SessionCacheText);
        Assert.Equal("639,086（输入 633,965 / 输出 5,121）", snapshot.SessionTotalText);
        Assert.Equal("6", snapshot.SessionTurnsText);
        Assert.Equal("6 · API 耗时 1.2min", snapshot.SessionCallsText);
        Assert.True(snapshot.HasModels);
        var model = Assert.Single(snapshot.Models);
        Assert.Equal("deepseek-v4.1-flash", model.Name);
        Assert.Equal("输入 633,965 · 输出 5,121 · 调用 6 · 1.2min", model.Value);
    }

    [Fact]
    public void Snapshot_Hides_Fields_The_Backend_Did_Not_Return()
    {
        var usage = ContextBudget.FromPromptResult(Meta("""
        { "totalTokens": 1000 }
        """));

        var snapshot = ContextUsagePanel.Build(usage, 250000);
        Assert.Equal("Context 用量 · 1,000 / 250,000 (0%)", snapshot.Title);
        Assert.True(snapshot.HasTurn);
        Assert.False(snapshot.ShowModel);
        // 有回合用量就固定显示 Cache 行：未上报时文本为占位符 –，不能靠隐藏行让用户猜。
        Assert.True(snapshot.ShowTurnCache);
        Assert.Equal("–", snapshot.TurnCacheText);
        Assert.False(snapshot.ShowTurnInput);
        Assert.False(snapshot.ShowTurnOutput);
        Assert.False(snapshot.ShowTurnReasoning);
        Assert.False(snapshot.HasSession);
        Assert.False(snapshot.HasModels);
        Assert.Empty(snapshot.Models);
    }

    [Fact]
    public void Title_Uses_Context_While_Turn_Rows_Keep_Cost_Accumulation()
    {
        // Super 工具循环：3 次调用各 20k prompt / 1k output。成本输入 60,000，上下文仍是 20,000。
        var usage = new ContextUsage("super-model", 60_000, 3_000, 20_000, null, null, null);
        var snapshot = ContextUsagePanel.Build(usage, 128_000);
        Assert.Equal("Context 用量 · 20,000 / 128,000 (16%)", snapshot.Title);
        Assert.Equal("60,000", snapshot.TurnInputText);
        Assert.Equal("3,000", snapshot.TurnOutputText);
    }

    [Fact]
    public void PromptMeta_Parses_ModelUsage_And_Session_Cumulative()
    {
        var usage = ContextBudget.FromPromptResult(Meta("""
        {
          "totalTokens": 1000,
          "usage": {
            "inputTokens": 900,
            "outputTokens": 100,
            "totalTokens": 1000,
            "modelCalls": 2,
            "apiDurationMs": 1500,
            "modelUsage": {
              "model-a": { "inputTokens": 600, "outputTokens": 60, "modelCalls": 1 },
              "model-b": { "inputTokens": 300, "outputTokens": 40, "modelCalls": 1 }
            }
          }
        }
        """));

        Assert.NotNull(usage?.Session?.ModelUsage);
        Assert.Equal(2, usage!.Session!.ModelUsage!.Count);
        Assert.Equal(600, usage.Session.ModelUsage["model-a"].InputTokens);
        Assert.Equal(2, usage.Session.ModelCalls);
        Assert.Equal(1500, usage.Session.ApiDurationMs);
    }

    [Fact]
    public void Copy_Text_Contains_Turn_Session_And_Model_Sections()
    {
        var usage = ContextBudget.FromPromptResult(Meta("""
        {
          "modelId": "model-a",
          "inputTokens": 100,
          "outputTokens": 10,
          "totalTokens": 110,
          "cachedReadTokens": 50,
          "reasoningTokens": 5,
          "usage": {
            "inputTokens": 200,
            "outputTokens": 20,
            "totalTokens": 220,
            "cachedReadTokens": 100,
            "modelCalls": 2,
            "apiDurationMs": 1500,
            "numTurns": 2,
            "modelUsage": {
              "model-a": { "inputTokens": 200, "outputTokens": 20, "totalTokens": 220, "modelCalls": 2, "apiDurationMs": 1500 }
            }
          }
        }
        """));
        Assert.NotNull(usage);
        var vm = new ContextUsagePanelViewModel();
        vm.Update(usage, 128_000);

        var text = vm.BuildCopyText();
        Assert.Contains("Context 用量 · 110 / 128,000", text);
        Assert.Contains("回合用量", text);
        Assert.Contains("模型：model-a", text);
        Assert.Contains("会话累计", text);
        Assert.Contains("按模型", text);
        Assert.Contains("model-a：", text);
        Assert.Equal(text, vm.BuildCopyText());
    }

    [Fact]
    public void Copy_Text_Omits_Sections_The_Backend_Did_Not_Return()
    {
        var vm = new ContextUsagePanelViewModel();
        vm.Update(new ContextUsage("super-model", 60_000, 3_000, 20_000, null, null, null), 128_000);

        var text = vm.BuildCopyText();
        Assert.Contains("Context 用量 · 20,000 / 128,000 (16%)", text);
        Assert.Contains("回合用量", text);
        Assert.Contains("输入 tokens：60,000", text);
        Assert.Contains("输出 tokens：3,000", text);
        Assert.DoesNotContain("会话累计", text);
        Assert.DoesNotContain("按模型", text);
    }
}
