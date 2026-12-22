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
}
