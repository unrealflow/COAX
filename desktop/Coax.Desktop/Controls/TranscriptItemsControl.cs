using Avalonia.Controls;

namespace Coax.Desktop.Controls;

/// <summary>
/// 会话流列表：容器换成 <see cref="TranscriptRowHost"/>。
/// 其余 ItemsControl 行为不变；行模板仍由 App.axaml 的类型化 DataTemplates 决定。
/// </summary>
public sealed class TranscriptItemsControl : ItemsControl
{
    /// <summary>子类沿用 ItemsControl 的基础主题（ItemsPresenter / ScrollViewer 模板）。</summary>
    protected override Type StyleKeyOverride => typeof(ItemsControl);

    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey) =>
        new TranscriptRowHost();
}
