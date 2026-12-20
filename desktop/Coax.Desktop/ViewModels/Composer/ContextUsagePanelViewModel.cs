using System.Collections.Generic;
using Coax.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 输入栏上下文用量 hover 面板：持有最近一帧 <see cref="ContextUsagePanelSnapshot"/>，
/// 工具提示环（ContextDonut）与详细面板共用同一份用量，不在视图层二次折算。
/// </summary>
public sealed partial class ContextUsagePanelViewModel : ObservableObject
{
    private ContextUsagePanelSnapshot _snapshot =
        ContextUsagePanel.Build(null, ContextBudget.DefaultContextWindowTokens);

    public ContextUsagePanelSnapshot Snapshot
    {
        get => _snapshot;
        private set => SetProperty(ref _snapshot, value);
    }

    public void Update(ContextUsage? usage, int windowTokens) =>
        Snapshot = ContextUsagePanel.Build(usage, windowTokens);

    /// <summary>X-08：面板「复制用量」写入系统剪贴板的纯文本（与面板可见字段同源）。</summary>
    public string BuildCopyText()
    {
        var s = Snapshot;
        var lines = new List<string> { s.Title };
        if (s.HasTurn)
        {
            lines.Add("");
            lines.Add("回合用量");
            if (s.ShowModel) lines.Add($"模型：{s.ModelText}");
            if (s.ShowTurnCache) lines.Add($"Cache 命中率：{s.TurnCacheText}");
            if (s.ShowTurnInput) lines.Add($"输入 tokens：{s.TurnInputText}");
            if (s.ShowTurnOutput) lines.Add($"输出 tokens：{s.TurnOutputText}");
            if (s.ShowTurnReasoning) lines.Add($"推理 tokens：{s.TurnReasoningText}");
        }
        if (s.HasSession)
        {
            lines.Add("");
            lines.Add("会话累计");
            if (s.ShowSessionCache) lines.Add($"Cache 命中率：{s.SessionCacheText}");
            if (s.ShowSessionTotal) lines.Add($"总 tokens：{s.SessionTotalText}");
            if (s.ShowSessionCacheCreation) lines.Add($"缓存创建 tokens：{s.SessionCacheCreationText}");
            if (s.ShowSessionTurns) lines.Add($"轮次：{s.SessionTurnsText}");
            if (s.ShowSessionCalls) lines.Add($"模型调用：{s.SessionCallsText}");
        }
        if (s.HasModels)
        {
            lines.Add("");
            lines.Add("按模型");
            foreach (var row in s.Models) lines.Add($"{row.Name}：{row.Value}");
        }
        return string.Join("\n", lines);
    }
}
